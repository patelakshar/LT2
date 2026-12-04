using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PdfSolverMvc.Data;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

// Stores and applies deterministic user-verified text, header, and strikethrough correction rules.
public class CorrectionMemoryService
{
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
                ""Enabled"" INTEGER NOT NULL DEFAULT 1,
                ""HitCount"" INTEGER NOT NULL DEFAULT 0,
                ""CreatedAtUtc"" TEXT NOT NULL
            );");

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

    public async Task<int> ApplyEnabledRulesAsync(IList<PdfPageContent> pages, CancellationToken cancellationToken = default)
    {
        var rules = await _db.CorrectionRules
            .Where(r => r.Enabled)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

        int hits = ApplyRules(pages, rules);
        if (hits > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        return hits;
    }

    public static int ApplyRules(IList<PdfPageContent> pages, IReadOnlyList<CorrectionRule> rules)
    {
        if (pages == null || pages.Count == 0 || rules == null || rules.Count == 0)
            return 0;

        var activeRules = rules.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.FindText)).ToList();
        if (activeRules.Count == 0) return 0;

        int totalHits = 0;

        foreach (var page in pages)
        {
            if (page.TableRows == null || page.TableRows.Count == 0) continue;

            var headers = page.TableRows[0];
            bool pageModified = false;

            foreach (var rule in activeRules)
            {
                bool ColumnMatches(int colIdx)
                {
                    if (string.IsNullOrWhiteSpace(rule.ColumnFilter)) return true;
                    if (colIdx < headers.Count && !string.IsNullOrWhiteSpace(headers[colIdx]) &&
                        headers[colIdx].Replace("~~", "").Contains(rule.ColumnFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    return false;
                }

                if (rule.RuleType == CorrectionRuleType.RenameHeader)
                {
                    for (int c = 0; c < headers.Count; c++)
                    {
                        if (!ColumnMatches(c) || string.IsNullOrEmpty(headers[c])) continue;
                        var replaced = ReplacePreservingPlain(headers[c], rule.FindText, rule.ReplaceWith ?? string.Empty);
                        if (replaced != headers[c])
                        {
                            headers[c] = PdfPigStrikethroughService.NormalizeCellText(replaced);
                            rule.HitCount++;
                            totalHits++;
                            pageModified = true;
                        }
                    }
                    continue;
                }

                int startRow = page.TableRows.Count > 1 ? 1 : 0;
                for (int r = startRow; r < page.TableRows.Count; r++)
                {
                    var row = page.TableRows[r];
                    if (row == null) continue;

                    if (rule.RuleType == CorrectionRuleType.DeletedRowKeyword)
                    {
                        bool triggerFound = false;
                        for (int c = 0; c < row.Count; c++)
                        {
                            if (!ColumnMatches(c)) continue;
                            if (ContainsKeyword(row[c], rule.FindText))
                            {
                                triggerFound = true;
                                break;
                            }
                        }

                        if (!triggerFound) continue;

                        for (int c = 0; c < row.Count; c++)
                        {
                            if (c < headers.Count && headers[c].Contains("Remark", StringComparison.OrdinalIgnoreCase))
                            {
                                var cleanRem = PdfPigStrikethroughService.NormalizeCellText(row[c].Replace("~~", ""));
                                if (cleanRem != row[c])
                                {
                                    row[c] = cleanRem;
                                    pageModified = true;
                                }
                                continue;
                            }

                            var cell = row[c];
                            if (string.IsNullOrWhiteSpace(cell) || !Regex.IsMatch(cell, @"[A-Za-z0-9]")) continue;
                            if (!cell.Contains("~~"))
                            {
                                row[c] = PdfPigStrikethroughService.NormalizeCellText($"~~{cell.Trim()}~~");
                                rule.HitCount++;
                                totalHits++;
                                pageModified = true;
                            }
                        }
                        continue;
                    }

                    for (int c = 0; c < row.Count; c++)
                    {
                        if (!ColumnMatches(c) || string.IsNullOrWhiteSpace(row[c])) continue;
                        var orig = row[c];
                        string updated = orig;

                        switch (rule.RuleType)
                        {
                            case CorrectionRuleType.ReplaceText:
                                updated = ReplacePreservingPlain(orig, rule.FindText, rule.ReplaceWith ?? string.Empty);
                                break;
                            case CorrectionRuleType.ForcePlain:
                                if (orig.Contains("~~") && ContainsKeyword(orig, rule.FindText))
                                {
                                    updated = orig.Replace("~~", "");
                                }
                                break;
                            case CorrectionRuleType.ForceStrike:
                                if (!orig.Contains("~~") && Regex.IsMatch(orig, @"[A-Za-z0-9]") && ContainsKeyword(orig, rule.FindText))
                                {
                                    updated = $"~~{orig.Trim()}~~";
                                }
                                break;
                        }

                        if (updated != orig)
                        {
                            row[c] = PdfPigStrikethroughService.NormalizeCellText(updated);
                            rule.HitCount++;
                            totalHits++;
                            pageModified = true;
                        }
                    }
                }
            }

            if (pageModified)
            {
                var sb = new StringBuilder();
                foreach (var row in page.TableRows)
                {
                    int last = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
                    if (last >= 0) sb.AppendLine(string.Join(" | ", row.Take(last + 1)));
                }
                page.Content = sb.ToString().Trim();
            }
        }

        return totalHits;
    }

    private static bool ContainsKeyword(string cellText, string findText)
    {
        var plain = cellText.Replace("~~", "").Trim();
        var needle = findText.Trim();
        if (string.IsNullOrEmpty(plain) || string.IsNullOrEmpty(needle)) return false;
        return needle.Length <= 3
            ? plain.Equals(needle, StringComparison.OrdinalIgnoreCase)
            : plain.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReplacePreservingPlain(string cellText, string findText, string replaceWith)
    {
        if (cellText.Contains(findText, StringComparison.Ordinal))
        {
            return cellText.Replace(findText, replaceWith, StringComparison.Ordinal);
        }

        // Also match if findText wasn't found because ~~...~~ split part of the text
        var stripped = cellText.Replace("~~", "");
        if (!stripped.Contains(findText, StringComparison.Ordinal))
        {
            return cellText;
        }

        var replaced = stripped.Replace(findText, replaceWith, StringComparison.Ordinal);
        bool wholeStruck = cellText.Trim().StartsWith("~~") && cellText.Trim().EndsWith("~~") && !string.IsNullOrWhiteSpace(replaced);
        return wholeStruck ? $"~~{replaced.Trim()}~~" : replaced;
    }
}
