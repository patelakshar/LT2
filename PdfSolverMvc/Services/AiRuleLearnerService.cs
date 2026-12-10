using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

// Accuracy-gated 2-pass rule learner + bounded exception rescue:
// 1. Samples up to 2 <95% pages via Gemini to propose reusable CorrectionRules / full-page VendorTemplates.
// 2. Validates via local multi-tool re-extraction and AUTOMATICALLY rolls back any rules/templates that worsen accuracy.
// 3. Directly rescues up to 3 remaining <95% pages with Gemini Vision only if doing so strictly raises page accuracy.
public sealed class AiRuleLearnerService
{
    public const double TargetAccuracyThreshold = 95.0;
    public const int MaxSamplePagesPerRun = 1;
    public const int MaxDirectRescuePagesPerRun = 2;

    public sealed record RuleLearningOutcome(
        bool Success,
        int SampledPagesCount,
        int BeforeBelow95Count,
        int AfterBelow95Count,
        double BeforeAvgAccuracy,
        double AfterAvgAccuracy,
        int RulesAddedCount,
        int TemplatesAddedCount,
        int RescuedPagesCount,
        bool RolledBackBadRules,
        string Message,
        List<PdfPageContent>? UpdatedPages = null,
        string? ProviderUsed = null,
        GeminiTokenUsage? Usage = null);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true
    };

    private static readonly Regex GenericHeaderKeywordRegex = new(
        @"^(?:API\s+Standard|ISO\s+\d+|Copyright|All\s+rights\s+reserved|Page\s+\d+|Pump\s+datasheets|ANSI/API)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly IGeminiService? _geminiService;
    private readonly CorrectionMemoryService? _correctionMemory;
    private readonly VendorTemplateService? _vendorTemplate;
    private readonly IPdfExtractionService? _extractionService;
    private readonly RustWorkerService _rustWorkerService;
    private readonly ILogger<AiRuleLearnerService> _logger;

    public AiRuleLearnerService(
        ILogger<AiRuleLearnerService> logger,
        IGeminiService? geminiService = null,
        CorrectionMemoryService? correctionMemory = null,
        VendorTemplateService? vendorTemplate = null,
        IPdfExtractionService? extractionService = null,
        RustWorkerService? rustWorkerService = null)
    {
        _logger = logger;
        _geminiService = geminiService;
        _correctionMemory = correctionMemory;
        _vendorTemplate = vendorTemplate;
        _extractionService = extractionService;
        _rustWorkerService = rustWorkerService ?? new RustWorkerService();
    }

    public static string BuildRuleDiscoveryPrompt(string tablePreview, IReadOnlyList<string> missingTokens)
    {
        var miss = missingTokens.Count > 0 ? string.Join(", ", missingTokens.Take(40)) : "(layout/column shift)";
        var preview = tablePreview.Length > 2600 ? tablePreview[..2600] : tablePreview;

        return
            "You are inspecting ONE sample engineering PDF page whose deterministic local extraction dropped tokens or misaligned columns.\n" +
            $"MISSING SOURCE TOKENS: {miss}\n\n" +
            $"CURRENT LOCAL EXTRACTED GRID:\n{preview}\n\n" +
            "Propose ONLY reusable high-confidence rules so local tools recover dropped specification content cleanly.\n" +
            "Strict safety rules:\n" +
            "- NEVER propose rules that insert running headers, watermarks, or newline boilerplate.\n" +
            "- ONLY propose vendorTemplate if it defines real table/panel zones covering >= 60% page width and >= 35% page height.\n" +
            "- NEVER use document-wide headers (like 'API Standard 610', 'ISO 13709', 'Copyright') as matchKeyword; set vendorTemplate to null if unsure.\n" +
            "Return strict JSON matching:\n" +
            "{\n" +
            "  \"correctionRules\": [\n" +
            "    {\"ruleType\": \"ReplaceText|RenameHeader|ForcePlain|ForceStrike|DeletedRowKeyword|ForcePlainRow|SplitCellIntoRight|ShiftCellColumns|MergeBrokenRows\", \"columnFilter\": null, \"findText\": \"exact snippet (>=3 chars)\", \"replaceWith\": \"replacement\", \"reason\": \"short note\"}\n" +
            "  ],\n" +
            "  \"vendorTemplate\": null or {\n" +
            "    \"name\": \"Template Name\",\n" +
            "    \"matchKeyword\": \"specific table title on matching sheets\",\n" +
            "    \"zones\": [{\"name\": \"Zone 1\", \"leftPct\": 0, \"topPct\": 5, \"rightPct\": 100, \"bottomPct\": 95, \"columnBoundaryPcts\": \"35, 70\", \"rowTolerancePt\": 5.0}]\n" +
            "  },\n" +
            "  \"summary\": \"short explanation of why tokens were missed\"\n" +
            "}";
    }

    public static RuleProposalResult ParseRuleProposalJson(string? rawText, string providerName, GeminiTokenUsage? usage = null)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new RuleProposalResult(false, new(), null, Error: $"Empty response from {providerName}.", Usage: usage);
        }

        try
        {
            var cleaned = ExtractJsonObject(rawText);
            var payload = JsonSerializer.Deserialize<ProposalJsonPayload>(cleaned, JsonOptions);
            if (payload == null)
            {
                return new RuleProposalResult(false, new(), null, Error: $"Could not parse JSON rule proposal from {providerName}.", Usage: usage);
            }

            var safeRules = SanitizeProposedRules(payload.CorrectionRules);
            ProposedVendorTemplate? safeTpl = SanitizeProposedTemplate(payload.VendorTemplate);

            return new RuleProposalResult(
                true,
                safeRules,
                safeTpl,
                payload.Summary?.Trim(),
                Usage: usage);
        }
        catch (Exception ex)
        {
            return new RuleProposalResult(false, new(), null, Error: ex.Message, Usage: usage);
        }
    }

    public static List<ProposedCorrectionRule> SanitizeProposedRules(IEnumerable<ProposedRuleJson>? rawRules)
    {
        var results = new List<ProposedCorrectionRule>();
        if (rawRules == null) return results;

        foreach (var r in rawRules.Take(12))
        {
            if (r == null || string.IsNullOrWhiteSpace(r.FindText)) continue;
            var find = r.FindText.Trim();
            if (find.Length < 3 || find.Length > 200) continue;

            var rt = NormalizeRuleTypeName(r.RuleType);
            var col = string.IsNullOrWhiteSpace(r.ColumnFilter) ? null : r.ColumnFilter.Trim();
            var rep = r.ReplaceWith;

            if ((rt is "ReplaceText" or "RenameHeader") && string.Equals(find, rep?.Trim(), StringComparison.Ordinal))
            {
                continue;
            }
            // Reject rules that inject multiline boilerplate or watermarks/headers
            if (!string.IsNullOrWhiteSpace(rep) &&
                (rep.Contains('\n') || rep.Contains("ISO 13709", StringComparison.OrdinalIgnoreCase) || rep.Contains("Copyright", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            results.Add(new ProposedCorrectionRule(rt, col, find, rep, r.Reason?.Trim()));
        }

        return results;
    }

    public static ProposedVendorTemplate? SanitizeProposedTemplate(ProposedTemplateJson? rawTpl)
    {
        if (rawTpl == null || string.IsNullOrWhiteSpace(rawTpl.Name) || rawTpl.Zones == null || rawTpl.Zones.Count == 0)
        {
            return null;
        }

        var kw = string.IsNullOrWhiteSpace(rawTpl.MatchKeyword) ? null : rawTpl.MatchKeyword.Trim();
        if (kw == null || kw.Length < 4 || GenericHeaderKeywordRegex.IsMatch(kw))
        {
            return null;
        }

        var validZones = new List<TemplateZoneRule>();
        foreach (var z in rawTpl.Zones.Take(6))
        {
            if (z == null) continue;
            double l = Math.Clamp(z.LeftPct, 0, 99);
            double t = Math.Clamp(z.TopPct, 0, 99);
            double r = Math.Clamp(z.RightPct, l + 2, 100);
            double b = Math.Clamp(z.BottomPct, t + 2, 100);
            if (r - l < 10 || b - t < 5) continue;

            validZones.Add(new TemplateZoneRule
            {
                Name = string.IsNullOrWhiteSpace(z.Name) ? $"Zone {validZones.Count + 1}" : z.Name.Trim(),
                LeftPct = Math.Round(l, 1),
                TopPct = Math.Round(t, 1),
                RightPct = Math.Round(r, 1),
                BottomPct = Math.Round(b, 1),
                ColumnBoundaryPcts = string.IsNullOrWhiteSpace(z.ColumnBoundaryPcts) ? null : z.ColumnBoundaryPcts.Trim(),
                RowTolerancePt = z.RowTolerancePt is >= 1.5 and <= 20.0 ? z.RowTolerancePt : 5.0
            });
        }

        if (validZones.Count == 0) return null;

        // Require substantial width (>= 55%) and content-body area (>= 30%) so small figure boxes never wipe whole pages
        double spanW = validZones.Max(z => z.RightPct) - validZones.Min(z => z.LeftPct);
        double areaSum = validZones
            .Where(z => !z.Name.Contains("header", StringComparison.OrdinalIgnoreCase) && !z.Name.Contains("footer", StringComparison.OrdinalIgnoreCase))
            .Sum(z => (z.RightPct - z.LeftPct) * (z.BottomPct - z.TopPct) / 100.0);
        if (spanW < 55.0 || areaSum < 30.0)
        {
            return null;
        }

        return new ProposedVendorTemplate(rawTpl.Name.Trim(), kw, validZones);
    }

    public async Task<RuleLearningOutcome> LearnRulesAndReExtractAsync(
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        string pdfFilePath,
        string imageOutputDirectory,
        CancellationToken cancellationToken = default,
        string? jobId = null)
    {
        if (pages == null || pages.Count == 0 || !File.Exists(pdfFilePath))
        {
            return new RuleLearningOutcome(false, 0, 0, 0, 0, 0, 0, 0, 0, false, "Source PDF or extracted pages are missing.");
        }

        var workingPages = ClonePages(pages);
        var (beforeBelow95, beforeAvg) = ComputeAccuracyStats(workingPages);

        if (beforeBelow95 == 0)
        {
            return new RuleLearningOutcome(
                true, 0, 0, 0, beforeAvg, beforeAvg, 0, 0, 0, false,
                $"All verifiable pages already achieve >= 95% accuracy (avg {beforeAvg:0.0}%). No AI rule learning required.");
        }

        if (_geminiService is not { IsConfigured: true })
        {
            return new RuleLearningOutcome(
                false, 0, beforeBelow95, beforeBelow95, beforeAvg, beforeAvg, 0, 0, 0, false,
                $"Found {beforeBelow95} page(s) below 95% (avg {beforeAvg:0.0}%), but Cloud Gemini API is not configured.");
        }

        var failingPages = workingPages
            .Where(p => p.GroundTruthAvailable && p.WordAccuracy.HasValue && p.WordAccuracy.Value < TargetAccuracyThreshold)
            .OrderBy(p => p.WordAccuracy!.Value)
            .ToList();

        var samplePages = failingPages.Take(MaxSamplePagesPerRun).ToList();
        var rustAudit = _rustWorkerService.IsAvailable
            ? await _rustWorkerService.AuditDocumentAsync(pdfFilePath, cancellationToken)
            : null;

        var existingRules = _correctionMemory != null
            ? await _correctionMemory.GetAllRulesAsync(cancellationToken)
            : new List<CorrectionRule>();
        var seenRuleKeys = existingRules
            .Select(r => BuildRuleDedupKey(r.RuleType.ToString(), r.ColumnFilter, r.FindText))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var addedRuleIds = new List<int>();
        var addedTemplateIds = new List<int>();
        string providerUsed = _geminiService.ActiveModel;
        int totalIn = 0, totalOut = 0, totalThink = 0, totalTok = 0;

        // Pass 2: Ask AI to inspect 1-2 failing sample pages for reusable rules/templates
        foreach (var samplePg in samplePages)
        {
            var missing = new List<string>();
            if (rustAudit is { Available: true } && rustAudit.Pages.TryGetValue(samplePg.PageNumber, out var rustMeta))
            {
                (_, missing) = RustWorkerService.EvaluateCoverage(rustMeta.Tokens, samplePg.TableRows);
            }

            var preview = samplePg.TableRows.Count > 0
                ? string.Join("\n", samplePg.TableRows.Take(40).Select(r => string.Join(" | ", r)))
                : (samplePg.Content ?? string.Empty);

            RuleProposalResult proposal = await _geminiService.ProposeRulesFromPageAsync(pdfFilePath, samplePg.PageNumber - 1, preview, missing, cancellationToken);

            if (proposal.Usage != null)
            {
                totalIn += proposal.Usage.InputTokens;
                totalOut += proposal.Usage.OutputTokens;
                totalThink += proposal.Usage.ThinkingTokens;
                totalTok += proposal.Usage.TotalTokens;
            }

            if (!proposal.Success) continue;

            if (_correctionMemory != null)
            {
                foreach (var rule in proposal.CorrectionRules)
                {
                    var key = BuildRuleDedupKey(rule.RuleType, rule.ColumnFilter, rule.FindText);
                    if (!seenRuleKeys.Add(key)) continue;

                    var parsedType = Enum.TryParse<CorrectionRuleType>(rule.RuleType, ignoreCase: true, out var rt)
                        ? rt
                        : CorrectionRuleType.ReplaceText;
                    var saved = await _correctionMemory.AddRuleAsync(
                        parsedType,
                        rule.ColumnFilter,
                        rule.FindText,
                        rule.ReplaceWith,
                        pageFilter: null,
                        matchKeyword: null,
                        notes: rule.Reason,
                        cancellationToken);
                    addedRuleIds.Add(saved.Id);
                }
            }

            if (_vendorTemplate != null && proposal.Template != null)
            {
                var existingTpls = await _vendorTemplate.GetAllTemplatesAsync(cancellationToken);
                if (!existingTpls.Any(t => t.Name.Equals(proposal.Template.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    var zonesJson = JsonSerializer.Serialize(proposal.Template.Zones);
                    var savedTpl = await _vendorTemplate.SaveTemplateAsync(
                        proposal.Template.Name,
                        proposal.Template.MatchKeyword,
                        pageFilter: null,
                        zonesJson,
                        cancellationToken);
                    addedTemplateIds.Add(savedTpl.Id);
                }
            }
        }

        bool rolledBack = false;
        int rulesKept = addedRuleIds.Count;
        int templatesKept = addedTemplateIds.Count;

        // Pass 3: Re-extract locally and rollback immediately if newly proposed rules/templates do not improve accuracy
        if ((addedRuleIds.Count > 0 || addedTemplateIds.Count > 0) && _extractionService != null)
        {
            var reExtract = await _extractionService.ExtractAsync(
                pdfFilePath,
                ExtractionMode.MultiToolConsensus,
                imageOutputDirectory,
                jobId: jobId,
                progress: null,
                cancellationToken,
                vendorTemplateId: null);

            if (reExtract.Status != "Error")
            {
                int memHits = 0;
                if (_correctionMemory != null)
                {
                    memHits = await _correctionMemory.ApplyEnabledRulesAsync(reExtract.Pages, cancellationToken);
                }

                var (afterPass3Below95, afterPass3Avg) = ComputeAccuracyStats(reExtract.Pages);
                bool strictlyBetter = afterPass3Below95 < beforeBelow95 ||
                                      (afterPass3Below95 == beforeBelow95 && afterPass3Avg > beforeAvg + 0.05) ||
                                      (afterPass3Below95 <= beforeBelow95 && afterPass3Avg >= beforeAvg - 0.05 && memHits > 0);

                if (strictlyBetter)
                {
                    workingPages = reExtract.Pages;
                }
                else
                {
                    rolledBack = true;
                    rulesKept = 0;
                    templatesKept = 0;
                    if (_correctionMemory != null)
                    {
                        foreach (var rid in addedRuleIds) await _correctionMemory.DeleteRuleAsync(rid, cancellationToken);
                    }
                    if (_vendorTemplate != null)
                    {
                        foreach (var tid in addedTemplateIds) await _vendorTemplate.DeleteTemplateAsync(tid, cancellationToken);
                    }
                    _logger.LogWarning(
                        "Rolled back AI-proposed rules/templates because they worsened/failed accuracy (before={BeforeAvg:0.0}%/{BeforeLow}, after={AfterAvg:0.0}%/{AfterLow}).",
                        beforeAvg, beforeBelow95, afterPass3Avg, afterPass3Below95);
                }
            }
        }

        // Pass 4 (Direct Page Rescue): on up to 3 remaining <95% pages, ask AI Vision directly and keep ONLY if it beats local accuracy
        int rescuedPages = 0;
        var stillBelow95 = workingPages
            .Where(p => p.GroundTruthAvailable && p.WordAccuracy.HasValue && p.WordAccuracy.Value < TargetAccuracyThreshold)
            .OrderBy(p => p.WordAccuracy!.Value)
            .Take(MaxDirectRescuePagesPerRun)
            .ToList();

        foreach (var weakPg in stillBelow95)
        {
            var refText = weakPg.Content;
            GeminiExtractionResult aiPageRes = await _geminiService.ExtractTableFromPageImageAsync(
                pdfFilePath, weakPg.PageNumber - 1, $"Improve page accuracy ({weakPg.WordAccuracy:0.0}% -> >=95%)", refText, cancellationToken);

            if (aiPageRes.Usage != null)
            {
                totalIn += aiPageRes.Usage.InputTokens;
                totalOut += aiPageRes.Usage.OutputTokens;
                totalThink += aiPageRes.Usage.ThinkingTokens;
                totalTok += aiPageRes.Usage.TotalTokens;
            }

            if (!aiPageRes.Success || aiPageRes.TableRows.Count == 0) continue;

            double oldAcc = weakPg.WordAccuracy ?? 0.0;
            double newAcc = ScoreRowsAgainstPageBaseline(weakPg, rustAudit, aiPageRes.TableRows, out int newMissing);
            if (newAcc > oldAcc + 0.1)
            {
                weakPg.TableRows = aiPageRes.TableRows;
                weakPg.Content = aiPageRes.Content;
                weakPg.WordCount = aiPageRes.Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                weakPg.WordAccuracy = Math.Round(newAcc, 1);
                weakPg.MissingWordCount = newMissing;
                weakPg.AccuracyStatus = newAcc >= TargetAccuracyThreshold ? "Verified (>=95%)" : $"Needs Review ({newAcc:0.0}%)";
                weakPg.ExtractionType = "AI (Gemini Rescue)";
                weakPg.ExtractionNotes = $"Upgraded accuracy via {providerUsed}: {oldAcc:0.0}% -> {newAcc:0.0}%.";
                rescuedPages++;
            }
        }

        var (finalBelow95, finalAvg) = ComputeAccuracyStats(workingPages);
        bool anyImprovement = rulesKept > 0 || templatesKept > 0 || rescuedPages > 0;
        var summaryMsg = new StringBuilder();
        if (anyImprovement)
        {
            summaryMsg.Append($"AI ({providerUsed}) checked {samplePages.Count} failing page(s): ");
            summaryMsg.Append($"learned {rulesKept} rule(s), {templatesKept} template(s), rescued {rescuedPages} page(s). ");
            summaryMsg.Append($"Accuracy: {beforeAvg:0.0}% -> {finalAvg:0.0}% (<95% pages: {beforeBelow95} -> {finalBelow95}).");
            if (rolledBack) summaryMsg.Append(" (Low-quality candidate templates were auto-rolled back.)");
        }
        else if (rolledBack)
        {
            summaryMsg.Append($"AI ({providerUsed}) proposed rules that dropped accuracy, so they were automatically rolled back. Kept your existing {beforeAvg:0.0}% extraction.");
        }
        else
        {
            summaryMsg.Append($"AI ({providerUsed}) inspected {samplePages.Count} page(s), and local extraction already matched/beat AI accuracy ({beforeAvg:0.0}%). Existing extraction preserved.");
        }

        return new RuleLearningOutcome(
            anyImprovement,
            samplePages.Count,
            beforeBelow95,
            finalBelow95,
            beforeAvg,
            finalAvg,
            rulesKept,
            templatesKept,
            rescuedPages,
            rolledBack,
            summaryMsg.ToString(),
            UpdatedPages: anyImprovement ? workingPages : null,
            ProviderUsed: providerUsed,
            Usage: totalTok > 0 ? new GeminiTokenUsage(providerUsed, totalIn, totalOut, totalThink, totalTok) : null);
    }

    private static (int Below95Count, double AvgAccuracy) ComputeAccuracyStats(IList<PdfPageContent> pages)
    {
        var verifiable = pages
            .Where(p => p.GroundTruthAvailable && p.WordAccuracy.HasValue)
            .ToList();
        if (verifiable.Count == 0) return (0, 100.0);

        int below = verifiable.Count(p => p.WordAccuracy!.Value < TargetAccuracyThreshold);
        double avg = Math.Round(verifiable.Average(p => p.WordAccuracy!.Value), 1);
        return (below, avg);
    }

    private static double ScoreRowsAgainstPageBaseline(
        PdfPageContent existingPage,
        RustWorkerService.RustDocumentAudit? rustAudit,
        List<List<string>> candidateRows,
        out int missingCount)
    {
        missingCount = 0;
        if (rustAudit is { Available: true } &&
            rustAudit.Pages.TryGetValue(existingPage.PageNumber, out var rustPg) &&
            rustPg.Tokens.Count >= 12)
        {
            // Keep tokens that were present in existing extraction OR non-boilerplate Rust tokens
            var existingSet = existingPage.TableRows.SelectMany(r => r).ToList();
            var filtered = PdfExtractionService.FilterRustNoiseTokens(rustPg.Tokens, existingSet, existingSet);
            if (filtered.Count >= 12)
            {
                var (pct, miss) = RustWorkerService.EvaluateCoverage(filtered, candidateRows);
                missingCount = miss.Count;
                return pct;
            }
        }

        var baselineTokens = (existingPage.Content ?? string.Empty)
            .Replace("~~", " ")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2)
            .ToList();
        if (baselineTokens.Count >= 10)
        {
            var (pct, miss) = RustWorkerService.EvaluateCoverage(baselineTokens, candidateRows);
            missingCount = miss.Count;
            return pct;
        }

        return existingPage.WordAccuracy ?? 100.0;
    }

    private static List<PdfPageContent> ClonePages(List<PdfPageContent> source)
    {
        var json = JsonSerializer.Serialize(source);
        return JsonSerializer.Deserialize<List<PdfPageContent>>(json) ?? new List<PdfPageContent>();
    }

    private static string BuildRuleDedupKey(string ruleType, string? columnFilter, string findText) =>
        $"{ruleType.Trim()}|{(columnFilter ?? string.Empty).Trim()}|{findText.Trim()}";

    private static string NormalizeRuleTypeName(string? raw)
    {
        var t = (raw ?? string.Empty).Trim();
        return Enum.TryParse<CorrectionRuleType>(t, ignoreCase: true, out var parsed)
            ? parsed.ToString()
            : nameof(CorrectionRuleType.ReplaceText);
    }

    private static string ExtractJsonObject(string raw)
    {
        var s = raw.Trim();
        s = Regex.Replace(s, @"^```(?:json)?\s*|\s*```$", string.Empty, RegexOptions.IgnoreCase | RegexOptions.Singleline).Trim();
        int first = s.IndexOf('{');
        int last = s.LastIndexOf('}');
        return (first >= 0 && last > first) ? s[first..(last + 1)] : s;
    }

    public sealed class ProposalJsonPayload
    {
        public List<ProposedRuleJson>? CorrectionRules { get; set; }
        public ProposedTemplateJson? VendorTemplate { get; set; }
        public string? Summary { get; set; }
    }

    public sealed class ProposedRuleJson
    {
        public string? RuleType { get; set; }
        public string? ColumnFilter { get; set; }
        public string? FindText { get; set; }
        public string? ReplaceWith { get; set; }
        public string? Reason { get; set; }
    }

    public sealed class ProposedTemplateJson
    {
        public string? Name { get; set; }
        public string? MatchKeyword { get; set; }
        public List<ProposedZoneJson>? Zones { get; set; }
    }

    public sealed class ProposedZoneJson
    {
        public string? Name { get; set; }
        public double LeftPct { get; set; }
        public double TopPct { get; set; }
        public double RightPct { get; set; } = 100;
        public double BottomPct { get; set; } = 100;
        public string? ColumnBoundaryPcts { get; set; }
        public double RowTolerancePt { get; set; } = 5.0;
    }
}
