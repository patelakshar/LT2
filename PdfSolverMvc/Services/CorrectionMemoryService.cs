using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PdfSolverMvc.Data;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

/// <summary>
/// Stores and applies deterministic user-verified text, header, cell-split, column-shift, row-merge, and strikethrough correction rules.
/// </summary>
public class CorrectionMemoryService
{
    public sealed record RuleMatchSample(
        int PageNumber,
        int RowIndex,
        int ColumnIndex,
        string ColumnName,
        string Before,
        string After);

    public sealed record RulePreviewResult(
        int MatchCount,
        int PageCount,
        List<RuleMatchSample> Samples);

    public sealed record CorrectionRuleSuggestion(
        CorrectionRuleType RuleType,
        string? ColumnFilter,
        string FindText,
        string? ReplaceWith,
        int MatchCount,
        string PagesSummary,
        string Reason);

    private readonly AppDbContext _db;

    public CorrectionMemoryService(AppDbContext db)
    {
        _db = db;
    }

    public static void EnsureSchemaAndSeed(AppDbContext db)
    {
        db.Database.ExecuteSqlRaw(@"
            CREATE TABLE IF NOT EXISTS ""CorrectionRules"" (
                ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_CorrectionRules"" PRIMARY KEY AUTOINCREMENT,
                ""RuleType"" INTEGER NOT NULL DEFAULT 0,
                ""ColumnFilter"" TEXT NULL,
                ""FindText"" TEXT NOT NULL,
                ""ReplaceWith"" TEXT NULL,
                ""PageFilter"" TEXT NULL,
                ""MatchKeyword"" TEXT NULL,
                ""Notes"" TEXT NULL,
                ""Enabled"" INTEGER NOT NULL DEFAULT 1,
                ""HitCount"" INTEGER NOT NULL DEFAULT 0,
                ""LastRunHitCount"" INTEGER NOT NULL DEFAULT 0,
                ""RejectedCount"" INTEGER NOT NULL DEFAULT 0,
                ""CreatedAtUtc"" TEXT NOT NULL
            );");

        string[] extraCols =
        {
            @"ALTER TABLE ""CorrectionRules"" ADD COLUMN ""PageFilter"" TEXT NULL;",
            @"ALTER TABLE ""CorrectionRules"" ADD COLUMN ""MatchKeyword"" TEXT NULL;",
            @"ALTER TABLE ""CorrectionRules"" ADD COLUMN ""Notes"" TEXT NULL;",
            @"ALTER TABLE ""CorrectionRules"" ADD COLUMN ""LastRunHitCount"" INTEGER NOT NULL DEFAULT 0;",
            @"ALTER TABLE ""CorrectionRules"" ADD COLUMN ""RejectedCount"" INTEGER NOT NULL DEFAULT 0;"
        };
        foreach (var ddl in extraCols)
        {
            try { db.Database.ExecuteSqlRaw(ddl); } catch { }
        }

        if (!db.CorrectionRules.Any())
        {
            var now = DateTime.UtcNow;
            db.CorrectionRules.AddRange(
                new CorrectionRule { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = "Material", FindText = "Plug NPT", ReplaceWith = "Plug-NPT", Enabled = true, CreatedAtUtc = now },
                new CorrectionRule { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "QatarEnergy.", ReplaceWith = "Qatar Energy.", Enabled = true, CreatedAtUtc = now },
                new CorrectionRule { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "DBB G10mm", ReplaceWith = "DBB G 10mm", Enabled = true, CreatedAtUtc = now },
                new CorrectionRule { RuleType = CorrectionRuleType.ForcePlain, ColumnFilter = null, FindText = "To be provided later", Enabled = true, CreatedAtUtc = now },
                new CorrectionRule { RuleType = CorrectionRuleType.ForcePlain, ColumnFilter = "Remarks", FindText = "Newly added", Enabled = true, CreatedAtUtc = now },
                new CorrectionRule { RuleType = CorrectionRuleType.DeletedRowKeyword, ColumnFilter = "Remarks", FindText = "Deleted", Enabled = true, CreatedAtUtc = now }
            );
            db.SaveChanges();
        }
    }

    public Task<List<CorrectionRule>> GetAllRulesAsync(CancellationToken cancellationToken = default) =>
        _db.CorrectionRules.OrderByDescending(r => r.Id).ToListAsync(cancellationToken);

    public async Task<CorrectionRule> AddRuleAsync(
        CorrectionRuleType ruleType,
        string? columnFilter,
        string findText,
        string? replaceWith,
        CancellationToken cancellationToken = default) =>
        await AddRuleAsync(ruleType, columnFilter, findText, replaceWith, null, null, null, cancellationToken);

    public async Task<CorrectionRule> AddRuleAsync(
        CorrectionRuleType ruleType,
        string? columnFilter,
        string findText,
        string? replaceWith,
        string? pageFilter,
        string? matchKeyword,
        string? notes,
        CancellationToken cancellationToken = default)
    {
        string normFind = findText.Trim();
        string? normCol = string.IsNullOrWhiteSpace(columnFilter) ? null : columnFilter.Trim();
        string? normPage = string.IsNullOrWhiteSpace(pageFilter) ? null : pageFilter.Trim();
        string? normKw = string.IsNullOrWhiteSpace(matchKeyword) ? null : matchKeyword.Trim();
        string? normNotes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();

        var existing = await _db.CorrectionRules.FirstOrDefaultAsync(r =>
            r.RuleType == ruleType &&
            r.FindText == normFind &&
            r.ReplaceWith == replaceWith &&
            r.ColumnFilter == normCol &&
            r.PageFilter == normPage &&
            r.MatchKeyword == normKw,
            cancellationToken);

        if (existing != null)
        {
            existing.Enabled = true;
            if (normNotes != null) existing.Notes = normNotes;
            await _db.SaveChangesAsync(cancellationToken);
            return existing;
        }

        var entity = new CorrectionRule
        {
            RuleType = ruleType,
            ColumnFilter = normCol,
            FindText = normFind,
            ReplaceWith = replaceWith,
            PageFilter = normPage,
            MatchKeyword = normKw,
            Notes = normNotes,
            Enabled = true,
            CreatedAtUtc = DateTime.UtcNow
        };
        _db.CorrectionRules.Add(entity);
        await _db.SaveChangesAsync(cancellationToken);
        return entity;
    }

    public async Task<CorrectionRule?> UpdateRuleAsync(
        int id,
        CorrectionRuleType ruleType,
        string? columnFilter,
        string findText,
        string? replaceWith,
        string? pageFilter,
        string? matchKeyword,
        string? notes,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        var rule = await _db.CorrectionRules.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rule == null || string.IsNullOrWhiteSpace(findText)) return null;

        rule.RuleType = ruleType;
        rule.ColumnFilter = string.IsNullOrWhiteSpace(columnFilter) ? null : columnFilter.Trim();
        rule.FindText = findText.Trim();
        rule.ReplaceWith = replaceWith;
        rule.PageFilter = string.IsNullOrWhiteSpace(pageFilter) ? null : pageFilter.Trim();
        rule.MatchKeyword = string.IsNullOrWhiteSpace(matchKeyword) ? null : matchKeyword.Trim();
        rule.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        rule.Enabled = enabled;
        await _db.SaveChangesAsync(cancellationToken);
        return rule;
    }

    public async Task DeleteRuleAsync(int id, CancellationToken cancellationToken = default)
    {
        var rule = await _db.CorrectionRules.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rule != null)
        {
            _db.CorrectionRules.Remove(rule);
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<int> ApplyEnabledRulesAsync(IList<PdfPageContent> pages, CancellationToken cancellationToken = default)
    {
        var rules = await _db.CorrectionRules
            .Where(r => r.Enabled)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

        int hits = ApplyRules(pages, rules);
        if (hits > 0 || rules.Any(r => r.LastRunHitCount > 0))
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        return hits;
    }

    public static int ApplyRules(IList<PdfPageContent> pages, IReadOnlyList<CorrectionRule> rules) =>
        ApplyRulesCore(pages, rules, sampleCollector: null);

    public static int ApplyRulesWithSamples(IList<PdfPageContent> pages, IReadOnlyList<CorrectionRule> rules, List<RuleMatchSample> samples) =>
        ApplyRulesCore(pages, rules, sampleCollector: samples);

    public static RulePreviewResult PreviewRuleMatches(IList<PdfPageContent> pages, CorrectionRule candidateRule)
    {
        if (pages == null || pages.Count == 0 || string.IsNullOrWhiteSpace(candidateRule.FindText))
        {
            return new RulePreviewResult(0, 0, new List<RuleMatchSample>());
        }

        var clone = pages.Select(p => new PdfPageContent
        {
            PageNumber = p.PageNumber,
            ExtractionType = p.ExtractionType,
            Content = p.Content,
            TableRows = p.TableRows.Select(r => new List<string>(r)).ToList()
        }).ToList();

        var ruleCopy = new CorrectionRule
        {
            RuleType = candidateRule.RuleType,
            ColumnFilter = candidateRule.ColumnFilter,
            FindText = candidateRule.FindText,
            ReplaceWith = candidateRule.ReplaceWith,
            PageFilter = candidateRule.PageFilter,
            MatchKeyword = candidateRule.MatchKeyword,
            Enabled = true
        };

        var samples = new List<RuleMatchSample>();
        int hits = ApplyRulesCore(clone, new[] { ruleCopy }, samples);
        int affectedPages = samples.Select(s => s.PageNumber).Distinct().Count();
        return new RulePreviewResult(hits, affectedPages, samples.Take(6).ToList());
    }

    public static (bool Updated, string OldValue, string NewValue, string? HeaderName) EditSingleCell(
        IList<PdfPageContent> pages,
        int pageNumber,
        int rowIdx,
        int colIdx,
        string newValue)
    {
        var page = pages.FirstOrDefault(p => p.PageNumber == pageNumber);
        if (page?.TableRows == null || rowIdx < 0 || rowIdx >= page.TableRows.Count)
            return (false, string.Empty, string.Empty, null);

        var row = page.TableRows[rowIdx];
        if (colIdx < 0 || colIdx >= row.Count)
            return (false, string.Empty, string.Empty, null);

        string oldVal = row[colIdx] ?? string.Empty;
        string normalized = PdfPigStrikethroughService.NormalizeCellText(newValue ?? string.Empty);
        string? colHdr = GetColumnHeaderCandidates(page.TableRows, rowIdx, colIdx).FirstOrDefault();

        if (string.Equals(oldVal, normalized, StringComparison.Ordinal))
            return (false, oldVal, normalized, colHdr);

        row[colIdx] = normalized;
        RebuildPageContentAndCount(page);
        return (true, oldVal, normalized, colHdr);
    }

    public static List<CorrectionRuleSuggestion> SuggestRulesFromDocument(
        IList<PdfPageContent> pages,
        IReadOnlyCollection<CorrectionRule>? existingRules = null)
    {
        var suggestions = new List<CorrectionRuleSuggestion>();
        if (pages == null || pages.Count == 0) return suggestions;

        var existingKeys = (existingRules ?? Array.Empty<CorrectionRule>())
            .Select(r => $"{r.RuleType}|{r.ColumnFilter ?? ""}|{r.FindText}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        void TryAdd(CorrectionRuleType type, string? col, string find, string? replace, int count, SortedSet<int> pgs, string reason)
        {
            if (count <= 0 || string.IsNullOrWhiteSpace(find)) return;
            string key = $"{type}|{col ?? ""}|{find}";
            if (!existingKeys.Add(key)) return;
            string pgList = pgs.Count <= 4
                ? string.Join(", ", pgs)
                : $"{string.Join(", ", pgs.Take(3))} (+{pgs.Count - 3})";
            suggestions.Add(new CorrectionRuleSuggestion(type, col, find, replace, count, pgList, reason));
        }

        // 1. Stuck numeric + TitleCase colon label (e.g. "500Body:", "150-150Body:")
        var stuckColonCounts = new Dictionary<string, (int Count, SortedSet<int> Pages, string SampleRep)>(StringComparer.Ordinal);
        // 2. False strike on common non-deleted spec keywords (TOPCOAT, COATING, PTFE, ASTM, Newly added)
        var falseStrikeCounts = new Dictionary<(string Word, string? Col), (int Count, SortedSet<int> Pages)>();
        // 3. Lowercase-to-UpperCamel glued prose tokens (e.g. "valvesshall" or "coolingWATER")
        var gluedCounts = new Dictionary<string, (int Count, SortedSet<int> Pages, string Fixed)>(StringComparer.Ordinal);
        // 4. Orphaned continuation rows ending previous cell in "-Extended" or ","
        var mergeStartTokens = new Dictionary<string, (int Count, SortedSet<int> Pages)>(StringComparer.OrdinalIgnoreCase);

        string[] guardPlainKeywords = { "TOPCOAT", "COATING", "To be provided later", "Newly added", "WATER (A/G)" };

        foreach (var pg in pages)
        {
            if (pg.TableRows == null || pg.TableRows.Count == 0) continue;

            for (int r = 1; r < pg.TableRows.Count; r++)
            {
                var row = pg.TableRows[r];
                bool remarksDeleted = row.Any(c => c.Contains("Deleted", StringComparison.OrdinalIgnoreCase));
                bool allStruck = row.Count > 0 && row.Where(c => !string.IsNullOrWhiteSpace(c)).All(c => c.Trim().StartsWith("~~") && c.Trim().EndsWith("~~"));

                if (!IsZoneMarkerRow(row) && r >= 2 && !IsZoneMarkerRow(pg.TableRows[r - 1]))
                {
                    var nonEmpty = row.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
                    var prevRow = pg.TableRows[r - 1];
                    bool prevIncomplete = prevRow.Any(c => c.TrimEnd().EndsWith("- Extended", StringComparison.OrdinalIgnoreCase) || c.TrimEnd().EndsWith("-Extended", StringComparison.OrdinalIgnoreCase));
                    if (nonEmpty.Count == 1 && prevIncomplete)
                    {
                        var prefix = nonEmpty[0].Replace("~~", "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                        if (!string.IsNullOrEmpty(prefix) && prefix.Length >= 3)
                        {
                            mergeStartTokens.TryGetValue(prefix, out var cur);
                            var pgs = cur.Pages ?? new SortedSet<int>();
                            pgs.Add(pg.PageNumber);
                            mergeStartTokens[prefix] = (cur.Count + 1, pgs);
                        }
                    }
                }

                for (int c = 0; c < row.Count; c++)
                {
                    var cell = row[c];
                    if (string.IsNullOrWhiteSpace(cell)) continue;
                    string plain = cell.Replace("~~", "").Trim();

                    foreach (Match m in Regex.Matches(plain, @"\b(\d+(?:-\d+)?)(Body:|Trim:|Bonnet:|Gasket:|Bolts:)"))
                    {
                        string token = m.Value;
                        stuckColonCounts.TryGetValue(token, out var st);
                        var pgs = st.Pages ?? new SortedSet<int>();
                        pgs.Add(pg.PageNumber);
                        stuckColonCounts[token] = (st.Count + 1, pgs, $"{m.Groups[1].Value} {m.Groups[2].Value}");
                    }

                    if (!remarksDeleted && !allStruck && cell.Contains("~~"))
                    {
                        foreach (var kw in guardPlainKeywords)
                        {
                            if (cell.Contains($"~~{kw}", StringComparison.OrdinalIgnoreCase) ||
                                (plain.Contains(kw, StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(cell, $@"~~[^~]*{Regex.Escape(kw)}[^~]*~~", RegexOptions.IgnoreCase)))
                            {
                                string? hdr = GetColumnHeaderCandidates(pg.TableRows, r, c).FirstOrDefault();
                                var key = (kw, hdr);
                                falseStrikeCounts.TryGetValue(key, out var fs);
                                var pgs = fs.Pages ?? new SortedSet<int>();
                                pgs.Add(pg.PageNumber);
                                falseStrikeCounts[key] = (fs.Count + 1, pgs);
                            }
                        }
                    }

                    foreach (Match gm in Regex.Matches(plain, @"\b([a-z]{4,})([A-Z][a-z]{3,})\b"))
                    {
                        string glued = gm.Value;
                        gluedCounts.TryGetValue(glued, out var gl);
                        var pgs = gl.Pages ?? new SortedSet<int>();
                        pgs.Add(pg.PageNumber);
                        gluedCounts[glued] = (gl.Count + 1, pgs, $"{gm.Groups[1].Value} {gm.Groups[2].Value}");
                    }
                }
            }
        }

        foreach (var kv in stuckColonCounts.OrderByDescending(x => x.Value.Count).Take(4))
            TryAdd(CorrectionRuleType.ReplaceText, null, kv.Key, kv.Value.SampleRep, kv.Value.Count, kv.Value.Pages, "Split glued size and field label");

        foreach (var kv in falseStrikeCounts.OrderByDescending(x => x.Value.Count).Take(5))
            TryAdd(CorrectionRuleType.ForcePlain, kv.Key.Col, kv.Key.Word, null, kv.Value.Count, kv.Value.Pages, "Remove unintended strikethrough on specification term");

        foreach (var kv in mergeStartTokens.Where(x => x.Value.Count >= 2).OrderByDescending(x => x.Value.Count).Take(3))
            TryAdd(CorrectionRuleType.MergeBrokenRows, null, kv.Key, null, kv.Value.Count, kv.Value.Pages, "Merge orphaned wrapped continuation row into row above");

        foreach (var kv in gluedCounts.Where(x => x.Value.Count >= 2).OrderByDescending(x => x.Value.Count).Take(4))
            TryAdd(CorrectionRuleType.ReplaceText, null, kv.Key, kv.Value.Fixed, kv.Value.Count, kv.Value.Pages, "Insert missing space inside glued word pair");

        return suggestions;
    }

    private static int ApplyRulesCore(
        IList<PdfPageContent> pages,
        IReadOnlyList<CorrectionRule> rules,
        List<RuleMatchSample>? sampleCollector)
    {
        if (pages == null || pages.Count == 0 || rules == null || rules.Count == 0)
            return 0;

        var activeRules = rules.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.FindText)).ToList();
        if (activeRules.Count == 0) return 0;

        foreach (var r in activeRules) r.LastRunHitCount = 0;

        int totalHits = 0;
        foreach (var page in pages)
        {
            if (page.TableRows == null || page.TableRows.Count == 0) continue;
            bool pageModified = false;

            foreach (var rule in activeRules)
            {
                if (!RuleAppliesToPage(rule, page)) continue;

                int ruleHitsOnPage = rule.RuleType switch
                {
                    CorrectionRuleType.RenameHeader => ApplyRenameHeaderRule(page, rule, sampleCollector),
                    CorrectionRuleType.MergeBrokenRows => ApplyMergeBrokenRowsRule(page, rule, sampleCollector),
                    _ => ApplyDataRowsRule(page, rule, sampleCollector)
                };

                if (ruleHitsOnPage > 0)
                {
                    rule.HitCount += ruleHitsOnPage;
                    rule.LastRunHitCount += ruleHitsOnPage;
                    totalHits += ruleHitsOnPage;
                    pageModified = true;
                }
            }

            if (pageModified)
            {
                RebuildPageContentAndCount(page);
            }
        }

        return totalHits;
    }

    public static bool RuleAppliesToPage(CorrectionRule rule, PdfPageContent page)
    {
        if (!string.IsNullOrWhiteSpace(rule.PageFilter) &&
            !ToolRoutingRuleService.MatchesPageFilter(page.PageNumber, rule.PageFilter))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.MatchKeyword))
        {
            string haystack = !string.IsNullOrWhiteSpace(page.Content)
                ? page.Content
                : string.Join("\n", page.TableRows.Select(r => string.Join(" ", r)));
            if (!VendorTemplateService.MatchesKeywords(haystack, rule.MatchKeyword))
                return false;
        }

        return true;
    }

    private static bool ColumnMatches(List<List<string>> tableRows, int rowIdx, int colIdx, string? columnFilter)
    {
        if (string.IsNullOrWhiteSpace(columnFilter)) return true;
        string filter = NormalizeMatchWhitespace(columnFilter);
        foreach (var hdr in GetColumnHeaderCandidates(tableRows, rowIdx, colIdx))
        {
            if (hdr.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static int ApplyRenameHeaderRule(PdfPageContent page, CorrectionRule rule, List<RuleMatchSample>? samples)
    {
        int hits = 0;
        foreach (int hr in GetHeaderRowIndices(page.TableRows))
        {
            var hdrRow = page.TableRows[hr];
            for (int c = 0; c < hdrRow.Count; c++)
            {
                if (string.IsNullOrEmpty(hdrRow[c])) continue;
                if (!string.IsNullOrWhiteSpace(rule.ColumnFilter))
                {
                    string hdrPlain = NormalizeMatchWhitespace(hdrRow[c].Replace("~~", ""));
                    string filter = NormalizeMatchWhitespace(rule.ColumnFilter);
                    if (!hdrPlain.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                        !ColumnMatches(page.TableRows, hr + 1, c, rule.ColumnFilter))
                    {
                        continue;
                    }
                }

                var before = hdrRow[c];
                var replaced = ReplacePreservingPlain(before, rule.FindText, rule.ReplaceWith ?? string.Empty);
                if (replaced != before)
                {
                    var norm = PdfPigStrikethroughService.NormalizeCellText(replaced);
                    hdrRow[c] = norm;
                    samples?.Add(new RuleMatchSample(page.PageNumber, hr, c, before.Replace("~~", "").Trim(), before, norm));
                    hits++;
                }
            }
        }
        return hits;
    }

    private static int ApplyMergeBrokenRowsRule(PdfPageContent page, CorrectionRule rule, List<RuleMatchSample>? samples)
    {
        int hits = 0;
        var rows = page.TableRows;
        for (int r = 1; r < rows.Count; r++)
        {
            var row = rows[r];
            var prev = rows[r - 1];
            if (row == null || prev == null || IsZoneMarkerRow(row) || IsZoneMarkerRow(prev)) continue;

            bool matched = false;
            if (!string.IsNullOrWhiteSpace(rule.ColumnFilter))
            {
                for (int c = 0; c < row.Count; c++)
                {
                    if (ColumnMatches(rows, r, c, rule.ColumnFilter) && MatchesRulePattern(row[c], rule.FindText))
                    {
                        matched = true;
                        break;
                    }
                }
            }
            else
            {
                string joined = string.Join(" ", row.Where(x => !string.IsNullOrWhiteSpace(x)));
                matched = MatchesRulePattern(joined, rule.FindText);
            }

            if (!matched) continue;

            string beforePrev = string.Join(" | ", prev.Where(x => !string.IsNullOrWhiteSpace(x)));
            string rowSummary = string.Join(" | ", row.Where(x => !string.IsNullOrWhiteSpace(x)));
            while (prev.Count < row.Count) prev.Add(string.Empty);
            for (int c = 0; c < row.Count; c++)
            {
                var val = row[c]?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(val)) continue;
                prev[c] = string.IsNullOrWhiteSpace(prev[c])
                    ? val
                    : PdfPigStrikethroughService.NormalizeCellText($"{prev[c]} {val}");
            }
            string afterPrev = string.Join(" | ", prev.Where(x => !string.IsNullOrWhiteSpace(x)));
            samples?.Add(new RuleMatchSample(page.PageNumber, r - 1, 0, "Merged Row", $"{beforePrev}  (+row: {rowSummary})", afterPrev));
            rows.RemoveAt(r);
            r--;
            hits++;
        }
        return hits;
    }

    private static int ApplyDataRowsRule(PdfPageContent page, CorrectionRule rule, List<RuleMatchSample>? samples)
    {
        int hits = 0;
        int startRow = (page.TableRows.Count > 1 && !(rule.RuleType == CorrectionRuleType.ForcePlain && string.IsNullOrWhiteSpace(rule.ColumnFilter)))
            ? 1
            : 0;

        for (int r = startRow; r < page.TableRows.Count; r++)
        {
            var row = page.TableRows[r];
            if (row == null || IsZoneMarkerRow(row)) continue;

            if (rule.RuleType is CorrectionRuleType.DeletedRowKeyword or CorrectionRuleType.ForcePlainRow)
            {
                bool triggerFound = false;
                for (int c = 0; c < row.Count; c++)
                {
                    if (ColumnMatches(page.TableRows, r, c, rule.ColumnFilter) && MatchesRulePattern(row[c], rule.FindText))
                    {
                        triggerFound = true;
                        break;
                    }
                }
                if (!triggerFound) continue;

                for (int c = 0; c < row.Count; c++)
                {
                    var cell = row[c];
                    if (string.IsNullOrWhiteSpace(cell)) continue;
                    string colName = GetColumnHeaderCandidates(page.TableRows, r, c).FirstOrDefault() ?? $"Col {c + 1}";

                    if (rule.RuleType == CorrectionRuleType.ForcePlainRow)
                    {
                        if (!cell.Contains("~~")) continue;
                        var clean = PdfPigStrikethroughService.NormalizeCellText(cell.Replace("~~", ""));
                        if (clean != cell)
                        {
                            row[c] = clean;
                            samples?.Add(new RuleMatchSample(page.PageNumber, r, c, colName, cell, clean));
                            hits++;
                        }
                        continue;
                    }

                    if (GetColumnHeaderCandidates(page.TableRows, r, c).Any(h => h.Contains("Remark", StringComparison.OrdinalIgnoreCase)))
                    {
                        var cleanRem = PdfPigStrikethroughService.NormalizeCellText(cell.Replace("~~", ""));
                        if (cleanRem != cell)
                        {
                            row[c] = cleanRem;
                            samples?.Add(new RuleMatchSample(page.PageNumber, r, c, colName, cell, cleanRem));
                            hits++;
                        }
                        continue;
                    }

                    if (Regex.IsMatch(cell, @"[A-Za-z0-9]") && !cell.Contains("~~"))
                    {
                        var struck = PdfPigStrikethroughService.NormalizeCellText($"~~{cell.Trim()}~~");
                        row[c] = struck;
                        samples?.Add(new RuleMatchSample(page.PageNumber, r, c, colName, cell, struck));
                        hits++;
                    }
                }
                continue;
            }

            if (rule.RuleType == CorrectionRuleType.ShiftCellColumns)
            {
                hits += ApplyShiftColumnsOnRow(page.PageNumber, page.TableRows, r, rule, samples);
                continue;
            }

            for (int c = 0; c < row.Count; c++)
            {
                if (!ColumnMatches(page.TableRows, r, c, rule.ColumnFilter) || string.IsNullOrWhiteSpace(row[c])) continue;
                var orig = row[c];
                string colName = GetColumnHeaderCandidates(page.TableRows, r, c).FirstOrDefault() ?? $"Col {c + 1}";

                if (rule.RuleType == CorrectionRuleType.SplitCellIntoRight)
                {
                    if (TrySplitCellIntoAdjacentColumn(row, c, rule.FindText, rule.ReplaceWith, out string splitSummaryBefore, out string splitSummaryAfter))
                    {
                        samples?.Add(new RuleMatchSample(page.PageNumber, r, c, colName, splitSummaryBefore, splitSummaryAfter));
                        hits++;
                        c++;
                    }
                    continue;
                }

                string updated = orig;
                switch (rule.RuleType)
                {
                    case CorrectionRuleType.ReplaceText:
                        updated = ReplacePreservingPlain(orig, rule.FindText, rule.ReplaceWith ?? string.Empty);
                        break;
                    case CorrectionRuleType.ForcePlain:
                        if (orig.Contains("~~") && MatchesRulePattern(orig, rule.FindText))
                            updated = orig.Replace("~~", "");
                        break;
                    case CorrectionRuleType.ForceStrike:
                        if (!orig.Contains("~~") && Regex.IsMatch(orig, @"[A-Za-z0-9]") && MatchesRulePattern(orig, rule.FindText))
                            updated = $"~~{orig.Trim()}~~";
                        break;
                }

                if (updated != orig)
                {
                    var norm = PdfPigStrikethroughService.NormalizeCellText(updated);
                    row[c] = norm;
                    samples?.Add(new RuleMatchSample(page.PageNumber, r, c, colName, orig, norm));
                    hits++;
                }
            }
        }
        return hits;
    }

    private static int ApplyShiftColumnsOnRow(
        int pageNumber,
        List<List<string>> tableRows,
        int rowIdx,
        CorrectionRule rule,
        List<RuleMatchSample>? samples)
    {
        var row = tableRows[rowIdx];
        int offset = 1;
        if (!string.IsNullOrWhiteSpace(rule.ReplaceWith) &&
            int.TryParse(rule.ReplaceWith.Trim().TrimStart('+'), out int parsed) &&
            parsed != 0)
        {
            offset = Math.Clamp(parsed, -10, 10);
        }

        int hits = 0;
        var indices = offset > 0
            ? Enumerable.Range(0, row.Count).Reverse()
            : Enumerable.Range(0, row.Count);

        foreach (int c in indices)
        {
            if (c >= row.Count || string.IsNullOrWhiteSpace(row[c])) continue;
            if (!ColumnMatches(tableRows, rowIdx, c, rule.ColumnFilter)) continue;
            if (!MatchesRulePattern(row[c], rule.FindText)) continue;

            int target = c + offset;
            if (target < 0) continue;
            while (row.Count <= target) row.Add(string.Empty);
            if (!string.IsNullOrWhiteSpace(row[target])) continue;

            string moved = row[c];
            string colName = GetColumnHeaderCandidates(tableRows, rowIdx, c).FirstOrDefault() ?? $"Col {c + 1}";
            row[target] = moved;
            row[c] = string.Empty;
            samples?.Add(new RuleMatchSample(pageNumber, rowIdx, c, colName, $"Col {c + 1}: {moved}", $"Col {target + 1}: {moved}"));
            hits++;
        }
        return hits;
    }

    private static bool TrySplitCellIntoAdjacentColumn(
        List<string> row,
        int c,
        string findText,
        string? replaceWith,
        out string beforeSummary,
        out string afterSummary)
    {
        beforeSummary = string.Empty;
        afterSummary = string.Empty;
        string orig = row[c];
        if (string.IsNullOrWhiteSpace(orig) || string.IsNullOrWhiteSpace(findText)) return false;

        string? leftPart = null;
        string? rightPart = null;

        if (findText.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
        {
            var pat = findText[6..];
            try
            {
                var m = Regex.Match(orig, pat, RegexOptions.CultureInvariant);
                if (m.Success && m.Groups.Count >= 3)
                {
                    leftPart = m.Groups[1].Value.Trim();
                    rightPart = m.Groups[2].Value.Trim();
                }
            }
            catch
            {
                return false;
            }
        }
        else
        {
            int idx = orig.IndexOf(findText, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;

            bool dropDelim = string.Equals(replaceWith?.Trim(), "drop-delim", StringComparison.OrdinalIgnoreCase) ||
                             findText.Trim() is "|" or ";";
            leftPart = orig[..idx].Trim();
            rightPart = dropDelim
                ? orig[(idx + findText.Length)..].Trim()
                : orig[idx..].Trim();
        }

        if (string.IsNullOrWhiteSpace(leftPart) || string.IsNullOrWhiteSpace(rightPart))
            return false;

        leftPart = PdfPigStrikethroughService.NormalizeCellText(leftPart);
        rightPart = PdfPigStrikethroughService.NormalizeCellText(rightPart);
        beforeSummary = c + 1 < row.Count ? $"{orig} | {row[c + 1]}" : orig;

        row[c] = leftPart;
        if (c + 1 >= row.Count)
        {
            row.Add(rightPart);
        }
        else if (string.IsNullOrWhiteSpace(row[c + 1]))
        {
            row[c + 1] = rightPart;
        }
        else
        {
            row[c + 1] = PdfPigStrikethroughService.NormalizeCellText($"{rightPart} {row[c + 1]}");
        }

        afterSummary = $"{row[c]} | {row[c + 1]}";
        return true;
    }

    private static void RebuildPageContentAndCount(PdfPageContent page)
    {
        var sb = new StringBuilder();
        foreach (var row in page.TableRows)
        {
            int last = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (last >= 0) sb.AppendLine(string.Join(" | ", row.Take(last + 1)));
        }
        page.Content = sb.ToString().Trim();
        page.WordCount = string.IsNullOrWhiteSpace(page.Content)
            ? 0
            : page.Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(t => t != "|");
    }

    private static bool MatchesRulePattern(string cellText, string findText)
    {
        if (findText.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return Regex.IsMatch(cellText.Replace("~~", ""), findText[6..], RegexOptions.IgnoreCase);
            }
            catch
            {
                return false;
            }
        }
        return ContainsKeyword(cellText, findText);
    }

    private static string NormalizeMatchWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return Regex.Replace(text.Trim(), @"\s+", " ");
    }

    private static bool IsZoneMarkerRow(List<string>? row)
    {
        if (row == null || row.Count == 0) return false;
        int nonEmpty = 0;
        string first = string.Empty;
        foreach (var c in row)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            nonEmpty++;
            if (nonEmpty == 1) first = c.Trim();
            else return false;
        }
        return nonEmpty == 1 && first.StartsWith('[') && first.EndsWith(']');
    }

    private static IEnumerable<int> GetHeaderRowIndices(List<List<string>> tableRows)
    {
        var indices = new SortedSet<int>();
        int topLimit = Math.Min(5, tableRows.Count);
        for (int i = 0; i < topLimit; i++)
        {
            if (!IsZoneMarkerRow(tableRows[i]))
                indices.Add(i);
        }
        for (int i = 0; i < tableRows.Count; i++)
        {
            if (!IsZoneMarkerRow(tableRows[i])) continue;
            for (int j = i + 1; j < Math.Min(tableRows.Count, i + 5); j++)
            {
                if (IsZoneMarkerRow(tableRows[j])) break;
                indices.Add(j);
            }
        }
        return indices;
    }

    private static IEnumerable<string> GetColumnHeaderCandidates(List<List<string>> tableRows, int rowIdx, int colIdx)
    {
        int zoneStart = 0;
        for (int i = Math.Min(rowIdx, tableRows.Count - 1); i >= 0; i--)
        {
            if (IsZoneMarkerRow(tableRows[i]))
            {
                zoneStart = i + 1;
                break;
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int maxHeaderEnd = Math.Min(rowIdx, Math.Min(tableRows.Count, zoneStart + 6));
        for (int r = zoneStart; r < maxHeaderEnd; r++)
        {
            var row = tableRows[r];
            if (colIdx < row.Count && !string.IsNullOrWhiteSpace(row[colIdx]))
            {
                string norm = NormalizeMatchWhitespace(row[colIdx].Replace("~~", ""));
                if (!string.IsNullOrEmpty(norm) && seen.Add(norm))
                    yield return norm;
            }
        }

        if (seen.Count == 0 && zoneStart > 0)
        {
            int fallbackEnd = Math.Min(tableRows.Count, 5);
            for (int r = 0; r < fallbackEnd; r++)
            {
                if (IsZoneMarkerRow(tableRows[r])) continue;
                var row = tableRows[r];
                if (colIdx < row.Count && !string.IsNullOrWhiteSpace(row[colIdx]))
                {
                    string norm = NormalizeMatchWhitespace(row[colIdx].Replace("~~", ""));
                    if (!string.IsNullOrEmpty(norm) && seen.Add(norm))
                        yield return norm;
                }
            }
        }
    }

    private static bool ContainsKeyword(string cellText, string findText)
    {
        var plain = NormalizeMatchWhitespace(cellText.Replace("~~", ""));
        var needle = NormalizeMatchWhitespace(findText);
        if (string.IsNullOrEmpty(plain) || string.IsNullOrEmpty(needle)) return false;
        if (needle.Length <= 3)
        {
            return Regex.IsMatch(plain, $@"(?<![A-Za-z0-9]){Regex.Escape(needle)}(?![A-Za-z0-9])", RegexOptions.IgnoreCase);
        }
        return plain.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReplacePreservingPlain(string cellText, string findText, string replaceWith)
    {
        if (string.IsNullOrEmpty(findText)) return cellText;

        if (cellText.Contains(findText, StringComparison.Ordinal))
        {
            return cellText.Replace(findText, replaceWith, StringComparison.Ordinal);
        }

        var stripped = cellText.Replace("~~", "");
        if (stripped.Contains(findText, StringComparison.Ordinal))
        {
            var replaced = stripped.Replace(findText, replaceWith, StringComparison.Ordinal);
            bool wholeStruck = cellText.Trim().StartsWith("~~") && cellText.Trim().EndsWith("~~") && !string.IsNullOrWhiteSpace(replaced);
            return wholeStruck ? $"~~{replaced.Trim()}~~" : replaced;
        }

        var parts = Regex.Split(findText.Trim(), @"\s+")
            .Where(p => p.Length > 0)
            .Select(Regex.Escape)
            .ToArray();
        if (parts.Length >= 2)
        {
            var wsPattern = string.Join(@"\s+", parts);
            if (Regex.IsMatch(cellText, wsPattern, RegexOptions.CultureInvariant))
            {
                return Regex.Replace(cellText, wsPattern, _ => replaceWith, RegexOptions.CultureInvariant);
            }
            if (Regex.IsMatch(stripped, wsPattern, RegexOptions.CultureInvariant))
            {
                var replaced = Regex.Replace(stripped, wsPattern, _ => replaceWith, RegexOptions.CultureInvariant);
                bool wholeStruck = cellText.Trim().StartsWith("~~") && cellText.Trim().EndsWith("~~") && !string.IsNullOrWhiteSpace(replaced);
                return wholeStruck ? $"~~{replaced.Trim()}~~" : replaced;
            }
        }

        return cellText;
    }
}
