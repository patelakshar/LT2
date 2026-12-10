using Microsoft.EntityFrameworkCore;
using PdfSolverMvc.Data;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

// Stores and evaluates user-configurable per-page multi-tool routing & consensus rules in SQLite.
public class ToolRoutingRuleService
{
    private readonly AppDbContext? _db;

    public ToolRoutingRuleService(AppDbContext? db = null)
    {
        _db = db;
    }

    public static void EnsureSchemaAndSeed(AppDbContext db)
    {
        db.Database.ExecuteSqlRaw(@"
            CREATE TABLE IF NOT EXISTS ""ToolRoutingRules"" (
                ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_ToolRoutingRules"" PRIMARY KEY AUTOINCREMENT,
                ""Name"" TEXT NOT NULL,
                ""PageFilter"" TEXT NULL,
                ""MatchKeyword"" TEXT NULL,
                ""Condition"" INTEGER NOT NULL DEFAULT 0,
                ""Strategy"" INTEGER NOT NULL DEFAULT 0,
                ""MaskExtractedImagesFromOcr"" INTEGER NOT NULL DEFAULT 1,
                ""PreserveStrikethrough"" INTEGER NOT NULL DEFAULT 1,
                ""Priority"" INTEGER NOT NULL DEFAULT 100,
                ""Enabled"" INTEGER NOT NULL DEFAULT 1,
                ""HitCount"" INTEGER NOT NULL DEFAULT 0,
                ""CreatedAtUtc"" TEXT NOT NULL
            );");

        if (!db.ToolRoutingRules.Any())
        {
            var now = DateTime.UtcNow;
            db.ToolRoutingRules.AddRange(
                new ToolRoutingRule
                {
                    Name = "Weak Page Multi-Tool Rescue (<95%)",
                    PageFilter = null,
                    MatchKeyword = null,
                    Condition = ToolRuleCondition.LowAccuracyBelow95,
                    Strategy = ToolRuleStrategy.ConsensusBest,
                    MaskExtractedImagesFromOcr = true,
                    PreserveStrikethrough = true,
                    Priority = 10,
                    Enabled = true,
                    CreatedAtUtc = now
                },
                new ToolRoutingRule
                {
                    Name = "CAD & Diagram Sheet: Mask Images + Vector/OCR",
                    PageFilter = null,
                    MatchKeyword = "GENERAL ARRANGEMENT;ELEVATION VIEW;DRAWING NO;BILL OF MATERIAL;TIE IN",
                    Condition = ToolRuleCondition.HasEmbeddedImages,
                    Strategy = ToolRuleStrategy.CombineVectorAndOcr,
                    MaskExtractedImagesFromOcr = true,
                    PreserveStrikethrough = true,
                    Priority = 20,
                    Enabled = true,
                    CreatedAtUtc = now
                },
                new ToolRoutingRule
                {
                    Name = "All Digital Tables: Full 4-Engine Consensus",
                    PageFilter = null,
                    MatchKeyword = null,
                    Condition = ToolRuleCondition.DigitalTablePage,
                    Strategy = ToolRuleStrategy.ConsensusBest,
                    MaskExtractedImagesFromOcr = true,
                    PreserveStrikethrough = true,
                    Priority = 50,
                    Enabled = false,
                    CreatedAtUtc = now
                }
            );
            db.SaveChanges();
        }
        else
        {
            var legacyCadRule = db.ToolRoutingRules.FirstOrDefault(r =>
                r.Name == "CAD & Diagram Sheet: Mask Images + Vector/OCR" &&
                r.MatchKeyword == "GENERAL ARRANGEMENT;ELEVATION;BILL OF MATERIAL;TIE IN");
            if (legacyCadRule != null)
            {
                legacyCadRule.MatchKeyword = "GENERAL ARRANGEMENT;ELEVATION VIEW;DRAWING NO;BILL OF MATERIAL;TIE IN";
                db.SaveChanges();
            }
        }
    }

    public Task<List<ToolRoutingRule>> GetAllRulesAsync(CancellationToken ct = default) =>
        _db == null
            ? Task.FromResult(new List<ToolRoutingRule>())
            : _db.ToolRoutingRules.OrderBy(r => r.Priority).ThenByDescending(r => r.Id).ToListAsync(ct);

    public async Task<ToolRoutingRule> AddRuleAsync(
        string name,
        string? pageFilter,
        string? matchKeyword,
        ToolRuleCondition condition,
        ToolRuleStrategy strategy,
        bool maskExtractedImagesFromOcr = true,
        bool preserveStrikethrough = true,
        int priority = 100,
        CancellationToken ct = default)
    {
        if (_db == null) throw new InvalidOperationException("Database context is unavailable.");

        var entity = new ToolRoutingRule
        {
            Name = string.IsNullOrWhiteSpace(name) ? $"{strategy} Rule" : name.Trim(),
            PageFilter = string.IsNullOrWhiteSpace(pageFilter) ? null : pageFilter.Trim(),
            MatchKeyword = string.IsNullOrWhiteSpace(matchKeyword) ? null : matchKeyword.Trim(),
            Condition = condition,
            Strategy = strategy,
            MaskExtractedImagesFromOcr = maskExtractedImagesFromOcr,
            PreserveStrikethrough = preserveStrikethrough,
            Priority = Math.Clamp(priority, 1, 999),
            Enabled = true,
            CreatedAtUtc = DateTime.UtcNow
        };
        _db.ToolRoutingRules.Add(entity);
        await _db.SaveChangesAsync(ct);
        return entity;
    }

    public async Task ToggleRuleAsync(int id, CancellationToken ct = default)
    {
        if (_db == null) return;
        var rule = await _db.ToolRoutingRules.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (rule != null)
        {
            rule.Enabled = !rule.Enabled;
            await _db.SaveChangesAsync(ct);
        }
    }

    public async Task DeleteRuleAsync(int id, CancellationToken ct = default)
    {
        if (_db == null) return;
        var rule = await _db.ToolRoutingRules.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (rule != null)
        {
            _db.ToolRoutingRules.Remove(rule);
            await _db.SaveChangesAsync(ct);
        }
    }

    public async Task IncrementHitCountsAsync(IEnumerable<int> ruleIds, CancellationToken ct = default)
    {
        if (_db == null) return;
        var idCounts = ruleIds.Where(id => id > 0).GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
        if (idCounts.Count == 0) return;

        var rules = await _db.ToolRoutingRules.Where(r => idCounts.Keys.Contains(r.Id)).ToListAsync(ct);
        foreach (var r in rules)
        {
            r.HitCount += idCounts[r.Id];
        }
        await _db.SaveChangesAsync(ct);
    }

    public static ToolRoutingRule? MatchRule(
        IReadOnlyList<ToolRoutingRule>? rules,
        int oneBasedPageNumber,
        string? pageText,
        bool isDigital,
        bool hasImages,
        bool isLowAccuracy,
        bool isScannedOrCad,
        bool isImperfectBelow100 = false)
    {
        if (rules == null || rules.Count == 0) return null;

        foreach (var rule in rules.Where(r => r.Enabled).OrderBy(r => r.Priority).ThenBy(r => r.Id))
        {
            if (!MatchesPageFilter(oneBasedPageNumber, rule.PageFilter)) continue;

            if (!string.IsNullOrWhiteSpace(rule.MatchKeyword))
            {
                if (string.IsNullOrWhiteSpace(pageText) || !VendorTemplateService.MatchesKeywords(pageText, rule.MatchKeyword))
                    continue;
            }

            bool condOk = rule.Condition switch
            {
                ToolRuleCondition.AnyPage => true,
                ToolRuleCondition.DigitalTablePage => isDigital,
                ToolRuleCondition.LowAccuracyBelow95 => isLowAccuracy,
                ToolRuleCondition.ScannedOrCadPage => isScannedOrCad,
                ToolRuleCondition.HasEmbeddedImages => hasImages,
                ToolRuleCondition.LowAccuracyBelow100 => isImperfectBelow100 || isLowAccuracy,
                _ => false
            };

            if (condOk) return rule;
        }

        return null;
    }

    public static bool MatchesPageFilter(int oneBasedPageNumber, string? pageFilter)
    {
        if (string.IsNullOrWhiteSpace(pageFilter) || pageFilter.Trim() == "*") return true;

        var parts = pageFilter.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in parts)
        {
            var token = raw.Trim();
            int dashIdx = token.IndexOf('-');
            if (dashIdx > 0 && dashIdx < token.Length - 1)
            {
                if (int.TryParse(token[..dashIdx].Trim(), out int start) &&
                    int.TryParse(token[(dashIdx + 1)..].Trim(), out int end))
                {
                    if (oneBasedPageNumber >= Math.Min(start, end) && oneBasedPageNumber <= Math.Max(start, end))
                        return true;
                }
            }
            else if (int.TryParse(token, out int single) && single == oneBasedPageNumber)
            {
                return true;
            }
        }

        return false;
    }
}
