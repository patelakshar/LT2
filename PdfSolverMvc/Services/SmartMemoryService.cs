using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSolverMvc.Data;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

/// <summary>
/// Smart Correction Memory orchestrator:
/// - Fingerprints sheet/document layouts (API 610, Pipe Class Index, Piping Components Matrix, CAD, etc.)
/// - Computes structural grid confidence beyond bag-of-words accuracy
/// - Safely evaluates &amp; applies scoped correction rules with blast-radius protection &amp; audit trail
/// - Supports per-document Undo, Scope Restriction, Pending Rule Approval, and Learn-First Batch Evaluation.
/// </summary>
public class SmartMemoryService
{
    public sealed record DocumentStructuralAssessment(
        double ConfidenceScore,
        double AvgWordAccuracy,
        double MinWordAccuracy,
        int GluedTokenCount,
        int BrokenContinuationCount,
        int RaggedRowCount,
        int SingleColumnFallbackPages,
        int WeakAccuracyPages,
        bool NeedsReview,
        string Summary);

    public sealed record AppliedSampleChange(
        int PageNumber,
        int RowIndex,
        int ColumnIndex,
        string ColumnName,
        string Before,
        string After);

    public sealed record AppliedRuleEntry(
        int RuleId,
        CorrectionRuleType RuleType,
        string? MatchKeyword,
        string? PageFilter,
        string FindText,
        string? ReplaceWith,
        int PagesMatched,
        int HitsApplied,
        bool Undone,
        List<AppliedSampleChange> Samples);

    public sealed record SkippedRuleEntry(
        int RuleId,
        CorrectionRuleType RuleType,
        string FindText,
        string Reason,
        bool IsSafetyBlocked);

    public sealed record SmartMemoryReport(
        string LayoutProfile,
        string? PrimaryKeyword,
        double BeforeConfidence,
        double AfterConfidence,
        int TotalRulesEvaluated,
        int TotalHitsApplied,
        DocumentStructuralAssessment BeforeAssessment,
        DocumentStructuralAssessment AfterAssessment,
        List<AppliedRuleEntry> AppliedRules,
        List<SkippedRuleEntry> SkippedOrBlockedRules);

    public sealed record PendingRuleSuggestion(
        string Key,
        CorrectionRuleType RuleType,
        string? ColumnFilter,
        string FindText,
        string? ReplaceWith,
        string? MatchKeyword,
        string? PageFilter,
        int MatchCount,
        int DocCount,
        string PagesSummary,
        string Reason,
        string Source);

    public sealed record LayoutClusterSummary(
        string ProfileKey,
        string? SuggestedKeyword,
        int DocCount,
        int PageCount,
        double AvgConfidence,
        int GluedTokens,
        int PendingRuleCount);

    public sealed record BatchDocReadinessRow(
        int DocumentId,
        string FileName,
        string LayoutProfile,
        int PageCount,
        double BeforeConfidence,
        double ProjectedAfterConfidence,
        double? WordAccuracy,
        int AppliedHits,
        int PendingSuggestions,
        bool NeedsReview);

    public sealed record BatchLearnReport(
        int SampleDocCount,
        int TotalPagesAnalyzed,
        double BeforeAvgConfidence,
        double ProjectedAfterAvgConfidence,
        int ReadyBeforeCount,
        int ReadyAfterCount,
        int AiTeacherCalls,
        int AiTokensUsed,
        List<LayoutClusterSummary> Clusters,
        List<BatchDocReadinessRow> Documents,
        List<PendingRuleSuggestion> Proposals,
        List<string> Notes);

    public sealed record DocumentComplexityAssessment(
        int ScoreOutOf10,
        string BadgeClass,
        string ExpectedRealLifeRange,
        double? MeasuredWordAccuracy,
        double StructuralConfidence,
        int MultiZonePages,
        int ScannedOrCadPages,
        int StrikethroughPages,
        int PagesWithImages,
        int WeakAccuracyPages,
        List<string> Factors,
        Dictionary<string, int> ToolPageCounts);

    private static readonly Regex GluedColonRegex = new(
        @"\b(?:\d{1,4}(?:-\d{1,4})?[A-Z][a-z]{2,15}:|[A-Za-z]{4,}[A-Z][a-z]{2,12}:)\s*",
        RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly AppDbContext _db;
    private readonly CorrectionMemoryService _memoryService;
    private readonly IGeminiService? _geminiService;
    private readonly ILogger<SmartMemoryService> _logger;

    public SmartMemoryService(
        AppDbContext db,
        CorrectionMemoryService? memoryService = null,
        IGeminiService? geminiService = null,
        ILogger<SmartMemoryService>? logger = null)
    {
        _db = db;
        _memoryService = memoryService ?? new CorrectionMemoryService(db);
        _geminiService = geminiService;
        _logger = logger ?? NullLogger<SmartMemoryService>.Instance;
    }

    public static (string ProfileKey, string? MatchKeyword) DetectPageProfile(PdfPageContent page)
    {
        string text = page.Content ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text) && page.TableRows is { Count: > 0 })
        {
            text = string.Join(" ", page.TableRows.Take(8).Select(r => string.Join(" ", r)));
        }

        string ext = page.ExtractionType ?? string.Empty;
        bool hasPipingComp = text.Contains("PIPING COMPONENTS", StringComparison.OrdinalIgnoreCase);
        bool hasMescOrDn = text.Contains("MESC", StringComparison.OrdinalIgnoreCase) ||
                           text.Contains("Nominal Diameter", StringComparison.OrdinalIgnoreCase);
        if (hasPipingComp && hasMescOrDn)
            return ("PIPING-COMPONENTS-MATRIX", "PIPING COMPONENTS");

        if (text.Contains("Pipe Class", StringComparison.OrdinalIgnoreCase) &&
            (text.Contains("Class Rating", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("Base Material", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("Corrosion", StringComparison.OrdinalIgnoreCase)))
            return ("PIPING-CLASS-INDEX", "Pipe Class");

        if (text.Contains("BRANCH", StringComparison.OrdinalIgnoreCase) &&
            text.Contains("HEADER", StringComparison.OrdinalIgnoreCase))
            return ("BRANCH-MATRIX", "BRANCH");

        if ((text.Contains("BOLT", StringComparison.OrdinalIgnoreCase) || text.Contains("STUD", StringComparison.OrdinalIgnoreCase)) &&
            (text.Contains("METRIC", StringComparison.OrdinalIgnoreCase) || text.Contains("UNC", StringComparison.OrdinalIgnoreCase) || text.Contains("ASME", StringComparison.OrdinalIgnoreCase)))
            return ("BOLTING-TABLE", "BOLT");

        if (text.Contains("API 610", StringComparison.OrdinalIgnoreCase) ||
            (text.Contains("CENTRIFUGAL", StringComparison.OrdinalIgnoreCase) && text.Contains("PUMP", StringComparison.OrdinalIgnoreCase)) ||
            (text.Contains("DATASHEET", StringComparison.OrdinalIgnoreCase) && text.Contains("RATED", StringComparison.OrdinalIgnoreCase)))
            return ("API-610-DATASHEET", "API 610");

        if (ext.Contains("CAD", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("BILL OF MATERIAL", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("ELEVATION VIEW", StringComparison.OrdinalIgnoreCase))
            return ("CAD-DRAWING", "BILL OF MATERIAL");

        if (ext.Contains("2-Panel Form Datasheet", StringComparison.OrdinalIgnoreCase))
            return ("TWO-PANEL-DATASHEET", null);

        if (hasPipingComp)
            return ("PIPING-COMPONENTS-MATRIX", "PIPING COMPONENTS");

        return ("GENERAL-SPEC", null);
    }

    public static (string SummaryProfile, string? PrimaryKeyword, Dictionary<int, (string Profile, string? Keyword)> PerPage)
        AnalyzeLayoutProfile(IList<PdfPageContent> pages)
    {
        var perPage = new Dictionary<int, (string Profile, string? Keyword)>();
        if (pages == null || pages.Count == 0)
            return ("GENERAL-SPEC", null, perPage);

        var counts = new Dictionary<string, (int Count, string? Keyword)>(StringComparer.OrdinalIgnoreCase);
        foreach (var pg in pages)
        {
            var prof = DetectPageProfile(pg);
            perPage[pg.PageNumber] = prof;
            if (!counts.TryGetValue(prof.ProfileKey, out var cur))
                counts[prof.ProfileKey] = (1, prof.MatchKeyword);
            else
                counts[prof.ProfileKey] = (cur.Count + 1, cur.Keyword ?? prof.MatchKeyword);
        }

        var specific = counts
            .Where(kv => !string.Equals(kv.Key, "GENERAL-SPEC", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(kv => kv.Value.Count)
            .ToList();

        if (specific.Count == 0)
            return ("GENERAL-SPEC", null, perPage);

        if (specific.Count == 1)
            return (specific[0].Key, specific[0].Value.Keyword, perPage);

        string summary = string.Join(" + ", specific.Take(2).Select(x => x.Key)) +
                         (specific.Count > 2 ? $" (+{specific.Count - 2})" : string.Empty);
        return (summary, specific[0].Value.Keyword, perPage);
    }

    public static DocumentComplexityAssessment AssessDocumentComplexity(
        IList<PdfPageContent> pages,
        string? documentModelUsed = null,
        SmartMemoryReport? existingAudit = null)
    {
        if (pages == null || pages.Count == 0)
        {
            return new DocumentComplexityAssessment(
                1,
                "bg-success bg-opacity-10 text-success border border-success border-opacity-25",
                "98-100%",
                null,
                100.0,
                0, 0, 0, 0, 0,
                new() { "Empty / no extracted pages" },
                new(StringComparer.OrdinalIgnoreCase));
        }

        var toolCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var uniqueProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int multiZonePages = 0;
        int scannedOrCadPages = 0;
        int struckPages = 0;
        int pagesWithImages = 0;
        var gtAcc = new List<double>();
        int weakPages = 0;

        foreach (var pg in pages)
        {
            var tool = pg.GetToolName(documentModelUsed);
            toolCounts[tool] = toolCounts.TryGetValue(tool, out int tc) ? tc + 1 : 1;

            var prof = DetectPageProfile(pg);
            if (!string.Equals(prof.ProfileKey, "GENERAL-SPEC", StringComparison.OrdinalIgnoreCase))
                uniqueProfiles.Add(prof.ProfileKey);

            var ext = pg.ExtractionType ?? string.Empty;
            if (ext.Contains("Multi-Zone", StringComparison.OrdinalIgnoreCase) ||
                ext.Contains("2-Panel", StringComparison.OrdinalIgnoreCase) ||
                ext.Contains("Column-Grid", StringComparison.OrdinalIgnoreCase))
            {
                multiZonePages++;
            }

            if (ext.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase) ||
                ext.Contains("Scanned", StringComparison.OrdinalIgnoreCase) ||
                ext.Contains("CAD", StringComparison.OrdinalIgnoreCase) ||
                ext.Contains("Image/Figure", StringComparison.OrdinalIgnoreCase))
            {
                scannedOrCadPages++;
            }

            if (pg.TableRows?.Any(r => r.Any(c => !string.IsNullOrEmpty(c) && c.Contains("~~"))) == true ||
                (!string.IsNullOrEmpty(pg.Content) && pg.Content.Contains("~~")))
            {
                struckPages++;
            }

            if (pg.Images?.Any(i => i.IsMeaningfulPhoto) == true)
                pagesWithImages++;

            if (pg.GroundTruthAvailable && pg.WordAccuracy.HasValue)
            {
                gtAcc.Add(pg.WordAccuracy.Value);
                if (pg.WordAccuracy.Value < 95.0) weakPages++;
            }
        }

        var assess = existingAudit?.AfterAssessment ?? EvaluateStructuralConfidence(pages);
        double? measuredWordAcc = gtAcc.Count > 0 ? Math.Round(gtAcc.Average(), 1) : null;

        var factors = new List<string>();
        if (scannedOrCadPages > 0) factors.Add($"{scannedOrCadPages} scanned/CAD/OCR page(s)");
        if (multiZonePages > 0) factors.Add($"{multiZonePages} multi-zone/matrix page(s)");
        if (struckPages > 0) factors.Add($"{struckPages} strikethrough revision page(s)");
        if (pagesWithImages > 0) factors.Add($"{pagesWithImages} embedded image/figure page(s)");
        if (uniqueProfiles.Count > 1) factors.Add($"{uniqueProfiles.Count} mixed sheet layouts");
        if (factors.Count == 0) factors.Add("Uniform digital vector layout");

        int score = 1;
        if (scannedOrCadPages > 0) score += scannedOrCadPages >= Math.Max(2, pages.Count / 2) ? 4 : 3;
        if (multiZonePages > 0) score += multiZonePages >= 5 ? 3 : 2;
        if (struckPages > 0) score += struckPages >= 5 ? 2 : 1;
        if (pagesWithImages > 0) score += 1;
        if (uniqueProfiles.Count >= 2) score += uniqueProfiles.Count >= 3 ? 2 : 1;
        if (pages.Count >= 10) score += pages.Count >= 30 ? 2 : 1;
        if (weakPages > 0) score += 1;
        score = Math.Clamp(score, 1, 10);

        string badgeClass = score <= 3
            ? "bg-success bg-opacity-10 text-success border border-success border-opacity-25"
            : score <= 6
                ? "bg-warning text-dark"
                : "bg-danger bg-opacity-10 text-danger border border-danger border-opacity-25";

        string expectedRange = score <= 3
            ? "~98-100%"
            : score <= 6
                ? "~93-98%"
                : "~82-94%";

        var orderedTools = toolCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        return new DocumentComplexityAssessment(
            score,
            badgeClass,
            expectedRange,
            measuredWordAcc,
            assess.ConfidenceScore,
            multiZonePages,
            scannedOrCadPages,
            struckPages,
            pagesWithImages,
            weakPages,
            factors,
            orderedTools);
    }

    public static DocumentStructuralAssessment EvaluateStructuralConfidence(IList<PdfPageContent> pages)
    {
        if (pages == null || pages.Count == 0)
            return new DocumentStructuralAssessment(0, 0, 0, 0, 0, 0, 0, 0, true, "No extracted pages.");

        int gluedCount = 0;
        int brokenContinuations = 0;
        int raggedRows = 0;
        int singleColFallbackPages = 0;
        int weakAccPages = 0;
        var gtAccuracies = new List<double>();

        foreach (var pg in pages)
        {
            if (pg.GroundTruthAvailable && pg.WordAccuracy.HasValue)
            {
                gtAccuracies.Add(pg.WordAccuracy.Value);
                if (pg.WordAccuracy.Value < 95.0)
                    weakAccPages++;
            }

            if (pg.TableRows == null || pg.TableRows.Count == 0) continue;
            if (pg.ExtractionType.Contains("Blank", StringComparison.OrdinalIgnoreCase) ||
                pg.ExtractionType.Contains("Image/Figure", StringComparison.OrdinalIgnoreCase))
                continue;

            int maxCols = pg.TableRows.Max(r => r.Count);
            bool intentionalProse = maxCols <= 1 && IsIntentionalCleanProsePage(pg);
            if (maxCols <= 1 && pg.WordCount >= 40 && !intentionalProse)
                singleColFallbackPages++;

            int nonSingleCellsRows = pg.TableRows.Count(r => r.Count(c => !string.IsNullOrWhiteSpace(c)) >= 2);
            bool mostlyMixedProseWithSmallTable = maxCols >= 2 && nonSingleCellsRows <= 2 && pg.TableRows.Count >= 10;

            for (int r = 0; r < pg.TableRows.Count; r++)
            {
                var row = pg.TableRows[r];
                int rowFilled = row.Count(c => !string.IsNullOrWhiteSpace(c));
                if (maxCols >= 4 && !mostlyMixedProseWithSmallTable && row.Count >= 2 && rowFilled >= 2 && row.Count + 2 < maxCols)
                    raggedRows++;

                for (int c = 0; c < row.Count; c++)
                {
                    var cell = row[c] ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(cell)) continue;
                    gluedCount += GluedColonRegex.Matches(cell).Count;
                }

                if (maxCols >= 4 && r >= 2 && row.Count >= 3 && string.IsNullOrWhiteSpace(row[0]))
                {
                    var prev = pg.TableRows[r - 1];
                    int prevFilled = prev.Count(x => !string.IsNullOrWhiteSpace(x));
                    if (prev.Count >= 3 && prevFilled >= 3 && !string.IsNullOrWhiteSpace(prev[0]) && rowFilled is >= 1 and <= 2)
                        brokenContinuations++;
                }
            }
        }

        double avgAcc = gtAccuracies.Count > 0 ? gtAccuracies.Average() : 100.0;
        double minAcc = gtAccuracies.Count > 0 ? gtAccuracies.Min() : 100.0;

        double penalty = 0.0;
        penalty += Math.Min(15.0, gluedCount * 1.5);
        penalty += Math.Min(10.0, brokenContinuations * 0.8);
        penalty += Math.Min(10.0, raggedRows * 1.2);
        penalty += Math.Min(18.0, singleColFallbackPages * 6.0);
        penalty += Math.Min(25.0, weakAccPages * 5.0);
        if (gtAccuracies.Count > 0 && avgAcc < 100.0)
            penalty += Math.Min(20.0, (100.0 - avgAcc) * 0.6);

        double score = Math.Round(Math.Clamp(100.0 - penalty, 0.0, 100.0), 1);
        bool needsReview = score < 95.0 || weakAccPages > 0 || singleColFallbackPages > 0;

        var parts = new List<string>();
        if (gluedCount > 0) parts.Add($"{gluedCount} glued label/colon(s)");
        if (brokenContinuations > 0) parts.Add($"{brokenContinuations} broken continuation row(s)");
        if (singleColFallbackPages > 0) parts.Add($"{singleColFallbackPages} 1-col fallback page(s)");
        if (weakAccPages > 0) parts.Add($"{weakAccPages} page(s) <95% word accuracy");
        string summary = parts.Count == 0
            ? "Clean structure · 0 structural anomalies detected"
            : string.Join(" · ", parts);

        return new DocumentStructuralAssessment(
            score,
            Math.Round(avgAcc, 1),
            Math.Round(minAcc, 1),
            gluedCount,
            brokenContinuations,
            raggedRows,
            singleColFallbackPages,
            weakAccPages,
            needsReview,
            summary);
    }

    private static bool IsIntentionalCleanProsePage(PdfPageContent pg)
    {
        if (pg.ExtractionType.Contains("Fallback", StringComparison.OrdinalIgnoreCase) ||
            pg.ExtractionType.Contains("Scanned", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (pg.GroundTruthAvailable && pg.WordAccuracy is < 95.0)
        {
            return false;
        }
        if (pg.ExtractionType.Contains("Prose", StringComparison.OrdinalIgnoreCase) ||
            pg.ExtractionType.Contains("Paragraph", StringComparison.OrdinalIgnoreCase) ||
            pg.ExtractionType.Contains("Clause", StringComparison.OrdinalIgnoreCase) ||
            pg.ExtractionType.Contains("Python", StringComparison.OrdinalIgnoreCase) ||
            pg.ExtractionType.Contains("Multi-Tool", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var lines = pg.TableRows.SelectMany(r => r).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        if (lines.Count < 3) return false;
        int wideTabPadding = lines.Count(l => Regex.IsMatch(l, @"\S\s{4,}\S"));
        if (wideTabPadding >= 2) return false;
        int flowingLines = lines.Count(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 4);
        return flowingLines >= Math.Max(2, (int)(lines.Count * 0.45));
    }

    public async Task<(SmartMemoryReport Report, List<PendingRuleSuggestion> PendingSuggestions)> ApplySmartRulesWithAuditAsync(
        IList<PdfPageContent> pages,
        CancellationToken cancellationToken = default,
        bool saveRuleHitCounts = true)
    {
        var layout = AnalyzeLayoutProfile(pages);
        var beforeAssess = EvaluateStructuralConfidence(pages);
        var allRules = await _db.CorrectionRules.OrderBy(r => r.Id).ToListAsync(cancellationToken);
        var enabledRules = allRules.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.FindText)).ToList();

        foreach (var r in allRules)
            r.LastRunHitCount = 0;

        var appliedEntries = new List<AppliedRuleEntry>();
        var skippedOrBlocked = new List<SkippedRuleEntry>();
        var safeRulesToApply = new List<CorrectionRule>();

        foreach (var rule in enabledRules)
        {
            // Broad unscoped rule guard after 3 user rejections
            if (rule.RejectedCount >= 3 &&
                string.IsNullOrWhiteSpace(rule.MatchKeyword) &&
                string.IsNullOrWhiteSpace(rule.PageFilter))
            {
                skippedOrBlocked.Add(new SkippedRuleEntry(
                    rule.Id,
                    rule.RuleType,
                    rule.FindText,
                    $"Skipped: rejected {rule.RejectedCount}× without sheet scope (set MatchKeyword to re-enable).",
                    IsSafetyBlocked: true));
                continue;
            }

            var matchingPages = pages
                .Where(p => p.TableRows is { Count: > 0 } && CorrectionMemoryService.RuleAppliesToPage(rule, p))
                .ToList();

            if (matchingPages.Count == 0)
            {
                string reason = !string.IsNullOrWhiteSpace(rule.MatchKeyword)
                    ? $"Scope mismatch: no page matched keyword '{rule.MatchKeyword}'"
                    : !string.IsNullOrWhiteSpace(rule.PageFilter)
                        ? $"Page filter '{rule.PageFilter}' outside document"
                        : "No populated table rows";
                skippedOrBlocked.Add(new SkippedRuleEntry(rule.Id, rule.RuleType, rule.FindText, reason, IsSafetyBlocked: false));
                continue;
            }

            // Pre-apply dry run on cloned matching pages
            var clonePages = ClonePages(matchingPages);
            var simRule = CloneRule(rule);
            var simSamples = new List<CorrectionMemoryService.RuleMatchSample>();
            int simHits = CorrectionMemoryService.ApplyRulesWithSamples(clonePages, new[] { simRule }, simSamples);

            if (simHits == 0)
            {
                skippedOrBlocked.Add(new SkippedRuleEntry(
                    rule.Id,
                    rule.RuleType,
                    rule.FindText,
                    "0 matching cells on candidate pages",
                    IsSafetyBlocked: false));
                continue;
            }

            string? safetyBlockReason = CheckBlastRadiusSafety(rule, simHits, simSamples);
            if (safetyBlockReason != null)
            {
                skippedOrBlocked.Add(new SkippedRuleEntry(
                    rule.Id,
                    rule.RuleType,
                    rule.FindText,
                    safetyBlockReason,
                    IsSafetyBlocked: true));
                continue;
            }

            safeRulesToApply.Add(rule);
        }

        int totalAppliedHits = 0;
        foreach (var rule in safeRulesToApply)
        {
            var ruleSamples = new List<CorrectionMemoryService.RuleMatchSample>();
            int matchedPageCount = pages.Count(p => p.TableRows is { Count: > 0 } && CorrectionMemoryService.RuleAppliesToPage(rule, p));
            int hits = CorrectionMemoryService.ApplyRulesWithSamples(pages, new[] { rule }, ruleSamples);
            if (hits > 0)
            {
                totalAppliedHits += hits;
                appliedEntries.Add(new AppliedRuleEntry(
                    rule.Id,
                    rule.RuleType,
                    rule.MatchKeyword,
                    rule.PageFilter,
                    rule.FindText,
                    rule.ReplaceWith,
                    matchedPageCount,
                    hits,
                    Undone: false,
                    ruleSamples.Take(6).Select(s => new AppliedSampleChange(
                        s.PageNumber, s.RowIndex, s.ColumnIndex, s.ColumnName, s.Before, s.After)).ToList()));
            }
        }

        if (saveRuleHitCounts && (totalAppliedHits > 0 || allRules.Any(r => r.LastRunHitCount > 0)))
        {
            await _db.SaveChangesAsync(cancellationToken);
        }

        var afterAssess = EvaluateStructuralConfidence(pages);
        var pendingSuggestions = DiscoverPendingSuggestions(pages, allRules, layout.PerPage);

        var report = new SmartMemoryReport(
            layout.SummaryProfile,
            layout.PrimaryKeyword,
            beforeAssess.ConfidenceScore,
            afterAssess.ConfidenceScore,
            enabledRules.Count,
            totalAppliedHits,
            beforeAssess,
            afterAssess,
            appliedEntries,
            skippedOrBlocked);

        return (report, pendingSuggestions);
    }

    public static List<PendingRuleSuggestion> DiscoverPendingSuggestions(
        IList<PdfPageContent> pages,
        IReadOnlyCollection<CorrectionRule> existingRules,
        Dictionary<int, (string Profile, string? Keyword)>? perPageProfiles = null,
        string sourceLabel = "0-Token Scanner")
    {
        perPageProfiles ??= AnalyzeLayoutProfile(pages).PerPage;
        var rawSuggestions = CorrectionMemoryService.SuggestRulesFromDocument(pages, existingRules);
        var result = new List<PendingRuleSuggestion>();

        foreach (var s in rawSuggestions)
        {
            string? inferredKeyword = InferKeywordForSuggestion(s.FindText, pages, perPageProfiles);
            string key = BuildSuggestionKey(s.RuleType, s.ColumnFilter, s.FindText, inferredKeyword);
            result.Add(new PendingRuleSuggestion(
                key,
                s.RuleType,
                s.ColumnFilter,
                s.FindText,
                s.ReplaceWith,
                inferredKeyword,
                PageFilter: null,
                s.MatchCount,
                DocCount: 1,
                s.PagesSummary,
                s.Reason,
                sourceLabel));
        }

        return result;
    }

    public async Task<(bool Ok, string Message, int RevertedCells)> UndoAppliedRuleOnDocumentAsync(
        PdfDocumentRecord doc,
        int ruleId,
        bool disableGlobally = false,
        CancellationToken cancellationToken = default)
    {
        if (doc == null) return (false, "Document not found.", 0);

        List<PdfPageContent>? pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson, JsonOptions);
        }
        catch
        {
            return (false, "Document page data could not be parsed.", 0);
        }
        if (pages == null || pages.Count == 0) return (false, "No pages in document.", 0);

        SmartMemoryReport? report = ParseReport(doc.MemoryAuditJson);
        var entry = report?.AppliedRules.FirstOrDefault(a => a.RuleId == ruleId);
        var rule = await _db.CorrectionRules.FirstOrDefaultAsync(r => r.Id == ruleId, cancellationToken);

        int reverted = 0;
        var touchedPages = new HashSet<int>();

        // 1. Reverse exact recorded sample cells first
        if (entry != null && !entry.Undone)
        {
            foreach (var sample in entry.Samples)
            {
                var pg = pages.FirstOrDefault(p => p.PageNumber == sample.PageNumber);
                if (pg?.TableRows == null || sample.RowIndex < 0 || sample.RowIndex >= pg.TableRows.Count) continue;
                var row = pg.TableRows[sample.RowIndex];
                if (sample.ColumnIndex < 0 || sample.ColumnIndex >= row.Count) continue;

                if (string.Equals(row[sample.ColumnIndex], sample.After, StringComparison.Ordinal))
                {
                    row[sample.ColumnIndex] = sample.Before;
                    reverted++;
                    touchedPages.Add(pg.PageNumber);
                }
            }
        }

        // 2. Also sweep remaining ReplaceText matches on candidate pages when hits exceeded sample cap
        if (rule is { RuleType: CorrectionRuleType.ReplaceText } && !string.IsNullOrWhiteSpace(rule.ReplaceWith))
        {
            foreach (var pg in pages)
            {
                if (pg.TableRows == null) continue;
                if (!string.IsNullOrWhiteSpace(rule.PageFilter) &&
                    !ToolRoutingRuleService.MatchesPageFilter(pg.PageNumber, rule.PageFilter))
                    continue;

                foreach (var row in pg.TableRows)
                {
                    for (int c = 0; c < row.Count; c++)
                    {
                        var val = row[c] ?? string.Empty;
                        if (val.Contains(rule.ReplaceWith, StringComparison.Ordinal))
                        {
                            row[c] = val.Replace(rule.ReplaceWith, rule.FindText, StringComparison.Ordinal);
                            reverted++;
                            touchedPages.Add(pg.PageNumber);
                        }
                    }
                }
            }
        }

        if (touchedPages.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var pg in pages)
            {
                if (touchedPages.Contains(pg.PageNumber))
                {
                    pg.Content = string.Join("\n", pg.TableRows.Select(r => string.Join(" | ", r.Where(c => !string.IsNullOrWhiteSpace(c)))));
                    pg.WordCount = string.IsNullOrWhiteSpace(pg.Content)
                        ? 0
                        : pg.Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                }
                sb.AppendLine($"--- Page {pg.PageNumber} ({pg.ExtractionType}) ---");
                sb.AppendLine(pg.Content);
                sb.AppendLine();
            }

            doc.PageTextsJson = JsonSerializer.Serialize(pages);
            doc.RawExtractedText = sb.ToString().Trim();
        }

        if (report != null)
        {
            var updatedEntries = report.AppliedRules
                .Select(a => a.RuleId == ruleId ? a with { Undone = true } : a)
                .ToList();
            var newAssess = EvaluateStructuralConfidence(pages);
            doc.StructuralConfidence = newAssess.ConfidenceScore;
            report = report with
            {
                AfterConfidence = newAssess.ConfidenceScore,
                AfterAssessment = newAssess,
                AppliedRules = updatedEntries
            };
            doc.MemoryAuditJson = JsonSerializer.Serialize(report);
        }

        if (rule != null)
        {
            rule.RejectedCount++;
            if (disableGlobally) rule.Enabled = false;
        }

        await _db.SaveChangesAsync(cancellationToken);
        return (true, $"Undid rule #{ruleId} across {reverted} cell(s)" + (disableGlobally ? " and disabled rule globally." : " and recorded feedback."), reverted);
    }

    public async Task<(bool Ok, string Message)> RestrictRuleScopeAsync(
        int ruleId,
        string? matchKeyword,
        string? pageFilter = null,
        CancellationToken cancellationToken = default)
    {
        var rule = await _db.CorrectionRules.FirstOrDefaultAsync(r => r.Id == ruleId, cancellationToken);
        if (rule == null) return (false, "Rule not found.");

        rule.MatchKeyword = string.IsNullOrWhiteSpace(matchKeyword) ? null : matchKeyword.Trim();
        if (pageFilter != null)
            rule.PageFilter = string.IsNullOrWhiteSpace(pageFilter) ? null : pageFilter.Trim();
        rule.RejectedCount = 0;
        await _db.SaveChangesAsync(cancellationToken);

        return (true, $"Restricted rule #{ruleId} to keyword '{rule.MatchKeyword ?? "All"}'" +
                      (string.IsNullOrWhiteSpace(rule.PageFilter) ? "." : $" (pages {rule.PageFilter})."));
    }

    public async Task<int> ApproveSuggestionsAsync(
        IReadOnlyList<PendingRuleSuggestion> approved,
        CancellationToken cancellationToken = default)
    {
        if (approved == null || approved.Count == 0) return 0;

        int existingCountBefore = await _db.CorrectionRules.CountAsync(cancellationToken);
        int added = 0;
        foreach (var item in approved)
        {
            if (string.IsNullOrWhiteSpace(item.FindText)) continue;
            await _memoryService.AddRuleAsync(
                item.RuleType,
                item.ColumnFilter,
                item.FindText,
                item.ReplaceWith,
                item.PageFilter,
                item.MatchKeyword,
                $"{item.Source}: {item.Reason}",
                cancellationToken);
            added++;
        }

        int existingCountAfter = await _db.CorrectionRules.CountAsync(cancellationToken);
        return Math.Max(existingCountAfter - existingCountBefore, added > 0 ? 1 : 0);
    }

    /// <summary>
    /// Automatically verifies and promotes high-confidence, non-destructive sheet-scoped rules
    /// so every processed document permanently teaches the memory engine without manual approvals.
    /// </summary>
    public async Task<(int PromotedCount, List<PendingRuleSuggestion> RemainingSuggestions)> AutoVerifyAndPromoteSafeSuggestionsAsync(
        IList<PdfPageContent> pages,
        IReadOnlyList<PendingRuleSuggestion> suggestions,
        CancellationToken cancellationToken = default)
    {
        if (pages == null || pages.Count == 0 || suggestions == null || suggestions.Count == 0)
        {
            return (0, suggestions?.ToList() ?? new List<PendingRuleSuggestion>());
        }

        var remaining = new List<PendingRuleSuggestion>();
        var promoted = new List<PendingRuleSuggestion>();

        foreach (var s in suggestions)
        {
            bool isNonDestructive = s.RuleType is CorrectionRuleType.ReplaceText or CorrectionRuleType.RenameHeader;
            bool hasScope = !string.IsNullOrWhiteSpace(s.MatchKeyword);
            bool validText = !string.IsNullOrWhiteSpace(s.FindText) &&
                             s.FindText.Trim().Length >= 4 &&
                             !string.IsNullOrWhiteSpace(s.ReplaceWith) &&
                             !string.Equals(s.FindText.Trim(), s.ReplaceWith.Trim(), StringComparison.Ordinal) &&
                             !s.ReplaceWith.Contains('\n');

            if (!isNonDestructive || !hasScope || !validText)
            {
                remaining.Add(s);
                continue;
            }

            var candidateRule = new CorrectionRule
            {
                RuleType = s.RuleType,
                ColumnFilter = s.ColumnFilter,
                FindText = s.FindText.Trim(),
                ReplaceWith = s.ReplaceWith,
                MatchKeyword = s.MatchKeyword,
                PageFilter = s.PageFilter,
                Enabled = true
            };

            var matching = pages.Where(p => p.TableRows is { Count: > 0 } && CorrectionMemoryService.RuleAppliesToPage(candidateRule, p)).ToList();
            if (matching.Count == 0)
            {
                remaining.Add(s);
                continue;
            }

            var beforeConf = EvaluateStructuralConfidence(matching).ConfidenceScore;
            var clones = ClonePages(matching);
            var samples = new List<CorrectionMemoryService.RuleMatchSample>();
            int hits = CorrectionMemoryService.ApplyRulesWithSamples(clones, new[] { candidateRule }, samples);
            if (hits == 0 || CheckBlastRadiusSafety(candidateRule, hits, samples) != null)
            {
                remaining.Add(s);
                continue;
            }

            var afterConf = EvaluateStructuralConfidence(clones).ConfidenceScore;
            if (afterConf < beforeConf)
            {
                remaining.Add(s);
                continue;
            }

            promoted.Add(s with { Source = $"Auto-Learned ({s.Source})" });
        }

        if (promoted.Count > 0)
        {
            await ApproveSuggestionsAsync(promoted, cancellationToken);
        }

        return (promoted.Count, remaining);
    }

    public async Task<BatchLearnReport> EvaluateSampleBatchAsync(
        IReadOnlyList<(PdfDocumentRecord Doc, List<PdfPageContent> Pages, string? PdfFilePath)> samples,
        bool useGeminiTeacher = false,
        CancellationToken cancellationToken = default,
        Action<int, int, string>? onProgress = null)
    {
        var notes = new List<string>();
        if (samples == null || samples.Count == 0)
        {
            return new BatchLearnReport(0, 0, 0, 0, 0, 0, 0, 0, new(), new(), new(), new() { "No sample documents supplied." });
        }

        var existingRules = await _db.CorrectionRules.OrderBy(r => r.Id).ToListAsync(cancellationToken);
        var mergedProposals = new Dictionary<string, PendingRuleSuggestion>(StringComparer.OrdinalIgnoreCase);
        var clusterAccum = new Dictionary<string, (string? Keyword, HashSet<int> DocIds, List<double> Confidences, int Pages, int Glued)>(StringComparer.OrdinalIgnoreCase);

        // Track 1 best-representative weak page per unique layout profile for optional Gemini Teacher
        var teacherCandidates = new Dictionary<string, (string? PdfPath, PdfPageContent Page, double Score)>(StringComparer.OrdinalIgnoreCase);
        var docAuditSnapshots = new List<(PdfDocumentRecord Doc, List<PdfPageContent> Pages, string Profile, DocumentStructuralAssessment BeforeAssess, int AppliedHits, int LocalProposals)>();

        int totalPages = 0;
        int totalSteps = Math.Max(1, samples.Count + (useGeminiTeacher ? 2 : 1));
        int stepIdx = 0;
        foreach (var (doc, origPages, pdfFilePath) in samples)
        {
            stepIdx++;
            onProgress?.Invoke(stepIdx, totalSteps, $"Smart Memory: Fingerprinting & auditing '{doc.OriginalFileName}' ({stepIdx}/{samples.Count})");
            totalPages += origPages.Count;
            var layout = AnalyzeLayoutProfile(origPages);
            var workingPages = ClonePages(origPages);
            var (report, docPending) = await ApplySmartRulesWithAuditAsync(workingPages, cancellationToken, saveRuleHitCounts: false);

            foreach (var p in docPending)
                MergeSuggestion(mergedProposals, p);

            var gtValues = workingPages.Where(p => p.GroundTruthAvailable && p.WordAccuracy.HasValue).Select(p => p.WordAccuracy!.Value).ToList();
            double docAcc = gtValues.Count > 0 ? gtValues.Average() : report.AfterAssessment.ConfidenceScore;
            docAuditSnapshots.Add((doc, workingPages, layout.SummaryProfile, report.AfterAssessment, report.TotalHitsApplied, docPending.Count));

            foreach (var pg in workingPages)
            {
                var (profKey, profKeyword) = layout.PerPage.TryGetValue(pg.PageNumber, out var pp)
                    ? (pp.Profile, pp.Keyword)
                    : DetectPageProfile(pg);
                var pgAssess = EvaluateStructuralConfidence(new[] { pg });

                if (!clusterAccum.TryGetValue(profKey, out var acc))
                    acc = (profKeyword, new HashSet<int>(), new List<double>(), 0, 0);
                acc.DocIds.Add(doc.Id);
                acc.Confidences.Add(pgAssess.ConfidenceScore);
                acc.Pages++;
                acc.Glued += pgAssess.GluedTokenCount;
                clusterAccum[profKey] = acc;

                if (!string.IsNullOrWhiteSpace(pdfFilePath) &&
                    pg.TableRows is { Count: >= 2 } &&
                    (!teacherCandidates.TryGetValue(profKey, out var curBest) || pgAssess.ConfidenceScore < curBest.Score))
                {
                    teacherCandidates[profKey] = (pdfFilePath, pg, pgAssess.ConfidenceScore);
                }
            }
        }

        int aiCalls = 0;
        int aiTokens = 0;
        if (useGeminiTeacher)
        {
            if (_geminiService is not { IsConfigured: true })
            {
                notes.Add("Gemini Teacher toggle was ON, but Gemini is disabled/unconfigured — used 0-token pattern scanner.");
            }
            else
            {
                foreach (var kv in teacherCandidates.OrderBy(k => k.Value.Score).Take(5))
                {
                    var cand = kv.Value;
                    if (string.IsNullOrWhiteSpace(cand.PdfPath) || !File.Exists(cand.PdfPath)) continue;

                    onProgress?.Invoke(samples.Count + 1, totalSteps, $"Gemini Teacher: Inspecting unique layout '{kv.Key}' (p.{cand.Page.PageNumber})");
                    string preview = string.Join("\n", cand.Page.TableRows.Take(24).Select(r => string.Join(" | ", r)));
                    var missingSample = cand.Page.MissingWordCount > 0
                        ? new List<string> { $"missingWords={cand.Page.MissingWordCount}" }
                        : new List<string>();

                    var teacherRes = await _geminiService.ProposeRulesFromPageAsync(
                        cand.PdfPath,
                        cand.Page.PageNumber - 1,
                        preview,
                        missingSample,
                        cancellationToken);

                    aiCalls++;
                    aiTokens += teacherRes.Usage?.TotalTokens ?? 0;

                    if (teacherRes.Success)
                    {
                        foreach (var pr in teacherRes.CorrectionRules)
                        {
                            if (!Enum.TryParse<CorrectionRuleType>(pr.RuleType, ignoreCase: true, out var rType))
                                rType = CorrectionRuleType.ReplaceText;
                            if (string.IsNullOrWhiteSpace(pr.FindText)) continue;

                            var profInfo = DetectPageProfile(cand.Page);
                            string key = BuildSuggestionKey(rType, pr.ColumnFilter, pr.FindText, profInfo.MatchKeyword);
                            if (existingRules.Any(r => r.RuleType == rType &&
                                string.Equals(r.FindText, pr.FindText, StringComparison.OrdinalIgnoreCase)))
                                continue;

                            MergeSuggestion(mergedProposals, new PendingRuleSuggestion(
                                key,
                                rType,
                                pr.ColumnFilter,
                                pr.FindText,
                                pr.ReplaceWith,
                                profInfo.MatchKeyword,
                                null,
                                MatchCount: 1,
                                DocCount: 1,
                                $"p.{cand.Page.PageNumber}",
                                pr.Reason ?? $"AI teacher pattern for {kv.Key}",
                                "Gemini Teacher"));
                        }
                    }
                }
                notes.Add($"Gemini Teacher inspected {aiCalls} representative sheet(s) ({aiTokens:N0} tokens) across unique layouts.");
            }
        }

        // Simulate applying all discovered batch proposals to estimate post-learning readiness
        onProgress?.Invoke(totalSteps, totalSteps, $"0-Token Scanner: Simulating {mergedProposals.Count} candidate rule(s) & Before -> After readiness");
        var candidateRules = mergedProposals.Values
            .Select(p => new CorrectionRule
            {
                RuleType = p.RuleType,
                ColumnFilter = p.ColumnFilter,
                FindText = p.FindText,
                ReplaceWith = p.ReplaceWith,
                MatchKeyword = p.MatchKeyword,
                PageFilter = p.PageFilter,
                Enabled = true
            })
            .ToList();

        var readinessRows = new List<BatchDocReadinessRow>();
        int readyBefore = 0;
        int readyAfter = 0;

        foreach (var snap in docAuditSnapshots)
        {
            double beforeConf = snap.BeforeAssess.ConfidenceScore;
            if (!snap.BeforeAssess.NeedsReview) readyBefore++;

            var simPages = ClonePages(snap.Pages);
            int simProposalHits = CorrectionMemoryService.ApplyRules(simPages, candidateRules);
            var afterAssess = EvaluateStructuralConfidence(simPages);
            if (!afterAssess.NeedsReview) readyAfter++;

            var gtAccs = snap.Pages.Where(p => p.GroundTruthAvailable && p.WordAccuracy.HasValue).Select(p => p.WordAccuracy!.Value).ToList();
            readinessRows.Add(new BatchDocReadinessRow(
                snap.Doc.Id,
                snap.Doc.OriginalFileName,
                snap.Profile,
                snap.Pages.Count,
                beforeConf,
                afterAssess.ConfidenceScore,
                gtAccs.Count > 0 ? Math.Round(gtAccs.Average(), 1) : null,
                snap.AppliedHits + simProposalHits,
                snap.LocalProposals,
                afterAssess.NeedsReview));
        }

        var proposalsList = mergedProposals.Values
            .OrderByDescending(p => p.DocCount)
            .ThenByDescending(p => p.MatchCount)
            .ToList();

        var clusters = clusterAccum
            .Select(kv => new LayoutClusterSummary(
                kv.Key,
                kv.Value.Keyword,
                kv.Value.DocIds.Count,
                kv.Value.Pages,
                Math.Round(kv.Value.Confidences.Average(), 1),
                kv.Value.Glued,
                proposalsList.Count(p => string.Equals(p.MatchKeyword ?? "GENERAL", kv.Value.Keyword ?? "GENERAL", StringComparison.OrdinalIgnoreCase))))
            .OrderByDescending(c => c.PageCount)
            .ToList();

        double beforeAvg = readinessRows.Count > 0 ? Math.Round(readinessRows.Average(r => r.BeforeConfidence), 1) : 0;
        double afterAvg = readinessRows.Count > 0 ? Math.Round(readinessRows.Average(r => r.ProjectedAfterConfidence), 1) : 0;

        return new BatchLearnReport(
            samples.Count,
            totalPages,
            beforeAvg,
            afterAvg,
            readyBefore,
            readyAfter,
            aiCalls,
            aiTokens,
            clusters,
            readinessRows,
            proposalsList,
            notes);
    }

    public static SmartMemoryReport? ParseReport(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<SmartMemoryReport>(json, JsonOptions); }
        catch { return null; }
    }

    public static List<PendingRuleSuggestion> ParseSuggestions(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<PendingRuleSuggestion>();
        try { return JsonSerializer.Deserialize<List<PendingRuleSuggestion>>(json, JsonOptions) ?? new List<PendingRuleSuggestion>(); }
        catch { return new List<PendingRuleSuggestion>(); }
    }

    private static string? CheckBlastRadiusSafety(
        CorrectionRule rule,
        int simHits,
        List<CorrectionMemoryService.RuleMatchSample> simSamples)
    {
        if (simSamples.Count == 0) return null;

        if (simSamples.Any(s => s.Before.Contains("[IMG:", StringComparison.OrdinalIgnoreCase) &&
                                !s.After.Contains("[IMG:", StringComparison.OrdinalIgnoreCase)))
        {
            return "Safety-blocked: would corrupt embedded [IMG: ...] anchor reference.";
        }

        if (rule.RuleType != CorrectionRuleType.DeletedRowKeyword &&
            rule.RuleType != CorrectionRuleType.ForcePlain &&
            rule.RuleType != CorrectionRuleType.ForcePlainRow)
        {
            int wipedCells = simSamples.Count(s => !string.IsNullOrWhiteSpace(s.Before) && string.IsNullOrWhiteSpace(s.After));
            if (wipedCells >= 4 && wipedCells >= simSamples.Count * 0.35)
            {
                return $"Safety-blocked: would clear {wipedCells}/{simSamples.Count} non-empty cells unexpectedly.";
            }
        }

        if (rule.RejectedCount > 0 &&
            string.IsNullOrWhiteSpace(rule.MatchKeyword) &&
            string.IsNullOrWhiteSpace(rule.PageFilter) &&
            simHits > 120)
        {
            return $"Safety-blocked: overly broad rule ({simHits} hits) with prior user rejection.";
        }

        return null;
    }

    private static string? InferKeywordForSuggestion(
        string findText,
        IList<PdfPageContent> pages,
        Dictionary<int, (string Profile, string? Keyword)> perPageProfiles)
    {
        var hitKeywords = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pg in pages)
        {
            if (pg.TableRows == null || pg.TableRows.Count == 0) continue;
            bool matched = pg.TableRows.Any(r => r.Any(c => !string.IsNullOrWhiteSpace(c) && c.Contains(findText, StringComparison.OrdinalIgnoreCase)));
            if (!matched) continue;
            if (perPageProfiles.TryGetValue(pg.PageNumber, out var prof) && !string.IsNullOrWhiteSpace(prof.Keyword))
            {
                hitKeywords[prof.Keyword] = hitKeywords.TryGetValue(prof.Keyword, out int cnt) ? cnt + 1 : 1;
            }
        }

        return hitKeywords.Count == 1
            ? hitKeywords.Keys.First()
            : hitKeywords.OrderByDescending(k => k.Value).Select(k => k.Key).FirstOrDefault();
    }

    private static string BuildSuggestionKey(CorrectionRuleType type, string? col, string find, string? keyword) =>
        $"{type}|{(col ?? string.Empty).Trim()}|{find.Trim()}|{(keyword ?? string.Empty).Trim()}";

    private static void MergeSuggestion(
        Dictionary<string, PendingRuleSuggestion> target,
        PendingRuleSuggestion incoming)
    {
        if (!target.TryGetValue(incoming.Key, out var existing))
        {
            target[incoming.Key] = incoming;
            return;
        }

        string source = existing.Source.Contains(incoming.Source, StringComparison.OrdinalIgnoreCase)
            ? existing.Source
            : $"{existing.Source} + {incoming.Source}";
        target[incoming.Key] = existing with
        {
            MatchCount = existing.MatchCount + incoming.MatchCount,
            DocCount = existing.DocCount + incoming.DocCount,
            Source = source
        };
    }

    private static List<PdfPageContent> ClonePages(IEnumerable<PdfPageContent> pages) =>
        pages.Select(p => new PdfPageContent
        {
            PageNumber = p.PageNumber,
            ExtractionType = p.ExtractionType,
            WordCount = p.WordCount,
            Content = p.Content,
            TableRows = p.TableRows.Select(r => new List<string>(r)).ToList(),
            WordAccuracy = p.WordAccuracy,
            MissingWordCount = p.MissingWordCount,
            ExtraWordCount = p.ExtraWordCount,
            GroundTruthAvailable = p.GroundTruthAvailable,
            AccuracyStatus = p.AccuracyStatus
        }).ToList();

    private static CorrectionRule CloneRule(CorrectionRule r) => new()
    {
        Id = r.Id,
        RuleType = r.RuleType,
        ColumnFilter = r.ColumnFilter,
        FindText = r.FindText,
        ReplaceWith = r.ReplaceWith,
        PageFilter = r.PageFilter,
        MatchKeyword = r.MatchKeyword,
        Enabled = true
    };
}
