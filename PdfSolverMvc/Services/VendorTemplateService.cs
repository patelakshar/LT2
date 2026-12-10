using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PdfSolverMvc.Data;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

// Pure non-AI rule & geometry template manager: lets users map page zones & column dividers
// once visually, then re-extracts matching vendor PDFs deterministically at 0 AI cost.
public class VendorTemplateService
{
    private readonly AppDbContext? _db;

    public VendorTemplateService(AppDbContext? db = null)
    {
        _db = db;
    }

    public static void EnsureSchema(AppDbContext db)
    {
        db.Database.ExecuteSqlRaw(@"
            CREATE TABLE IF NOT EXISTS ""VendorTemplates"" (
                ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_VendorTemplates"" PRIMARY KEY AUTOINCREMENT,
                ""Name"" TEXT NOT NULL,
                ""MatchKeyword"" TEXT NULL,
                ""PageFilter"" INTEGER NULL,
                ""ZonesJson"" TEXT NOT NULL,
                ""Enabled"" INTEGER NOT NULL DEFAULT 1,
                ""HitCount"" INTEGER NOT NULL DEFAULT 0,
                ""CreatedAtUtc"" TEXT NOT NULL
            );");
    }

    public Task<List<VendorTemplate>> GetAllTemplatesAsync(CancellationToken ct = default) =>
        _db == null
            ? Task.FromResult(new List<VendorTemplate>())
            : _db.VendorTemplates.OrderByDescending(t => t.Id).ToListAsync(ct);

    public async Task<VendorTemplate?> FindMatchingTemplateAsync(
        int? forcedTemplateId,
        int oneBasedPageNumber,
        string pageText,
        CancellationToken ct = default)
    {
        if (_db == null) return null;

        if (forcedTemplateId.HasValue)
        {
            var explicitTpl = await _db.VendorTemplates
                .FirstOrDefaultAsync(t => t.Id == forcedTemplateId.Value, ct);
            if (explicitTpl != null && (explicitTpl.PageFilter == null || explicitTpl.PageFilter == oneBasedPageNumber))
            {
                return explicitTpl;
            }
            return null;
        }

        if (string.IsNullOrWhiteSpace(pageText)) return null;

        var candidates = await _db.VendorTemplates
            .Where(t => t.Enabled && (t.PageFilter == null || t.PageFilter == oneBasedPageNumber))
            .OrderByDescending(t => t.Id)
            .ToListAsync(ct);

        foreach (var tpl in candidates)
        {
            if (MatchesKeywords(pageText, tpl.MatchKeyword))
            {
                return tpl;
            }
        }

        return null;
    }

    public static bool MatchesKeywords(string pageText, string? matchKeyword)
    {
        if (string.IsNullOrWhiteSpace(matchKeyword) || string.IsNullOrWhiteSpace(pageText))
            return false;

        var normalizedText = string.Join(" ", pageText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var orGroups = matchKeyword.Split(new[] { '|', ';' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var group in orGroups)
        {
            var andTerms = group.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToList();
            if (andTerms.Count > 0 && andTerms.All(term => normalizedText.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    public async Task IncrementHitCountAsync(int templateId, CancellationToken ct = default)
    {
        if (_db == null) return;
        var tpl = await _db.VendorTemplates.FirstOrDefaultAsync(t => t.Id == templateId, ct);
        if (tpl != null)
        {
            tpl.HitCount++;
            await _db.SaveChangesAsync(ct);
        }
    }

    public async Task<VendorTemplate> SaveTemplateAsync(
        string name,
        string? matchKeyword,
        int? pageFilter,
        string zonesJson,
        CancellationToken ct = default)
    {
        if (_db == null) throw new InvalidOperationException("Database context is required.");
        var tpl = new VendorTemplate
        {
            Name = name.Trim(),
            MatchKeyword = string.IsNullOrWhiteSpace(matchKeyword) ? null : matchKeyword.Trim(),
            PageFilter = pageFilter is > 0 ? pageFilter : null,
            ZonesJson = string.IsNullOrWhiteSpace(zonesJson) ? "[]" : zonesJson.Trim(),
            Enabled = true,
            CreatedAtUtc = DateTime.UtcNow
        };
        _db.VendorTemplates.Add(tpl);
        await _db.SaveChangesAsync(ct);
        return tpl;
    }

    public async Task ToggleTemplateAsync(int id, CancellationToken ct = default)
    {
        if (_db == null) return;
        var tpl = await _db.VendorTemplates.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tpl != null)
        {
            tpl.Enabled = !tpl.Enabled;
            await _db.SaveChangesAsync(ct);
        }
    }

    public async Task DeleteTemplateAsync(int id, CancellationToken ct = default)
    {
        if (_db == null) return;
        var tpl = await _db.VendorTemplates.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tpl != null)
        {
            _db.VendorTemplates.Remove(tpl);
            await _db.SaveChangesAsync(ct);
        }
    }

    public static async Task<(bool Success, List<List<string>> TableRows, string Content)> ExtractPageWithTemplateMultiToolAsync(
        double pageWidthPt,
        double pageHeightPt,
        IReadOnlyList<PdfPigStrikethroughService.WordBox> words,
        VendorTemplate template,
        string? pdfFilePath = null,
        int oneBasedPageNumber = 1,
        IReadOnlyList<PdfPigStrikethroughService.WordBox>? popplerWords = null,
        IReadOnlyList<PdfPigStrikethroughService.WordBox>? javaWords = null,
        IPaddleLocalService? paddleService = null,
        CancellationToken cancellationToken = default)
    {
        var tableRows = new List<List<string>>();
        if (pageWidthPt <= 0 || pageHeightPt <= 0)
            return (false, tableRows, string.Empty);

        var zones = template.GetZones()
            .Where(z => z.RightPct > z.LeftPct && z.BottomPct > z.TopPct)
            .OrderBy(z => z.TopPct)
            .ThenBy(z => z.LeftPct)
            .ToList();

        if (zones.Count == 0)
            return (false, tableRows, string.Empty);

        var bands = BuildHorizontalBands(zones);
        var usedWordIndices = new HashSet<int>();

        foreach (var band in bands)
        {
            var zoneExtractions = new List<ZoneExtractionResult>();
            foreach (var z in band)
            {
                var pref = (z.PreferredTool ?? "Auto").Trim();
                double xMin = (Math.Clamp(z.LeftPct, 0, 100) / 100.0) * pageWidthPt;
                double xMax = (Math.Clamp(z.RightPct, 0, 100) / 100.0) * pageWidthPt;
                double yTopPdf = pageHeightPt * (1.0 - Math.Clamp(z.TopPct, 0, 100) / 100.0);
                double yBotPdf = pageHeightPt * (1.0 - Math.Clamp(z.BottomPct, 0, 100) / 100.0);

                if (pref.Equals("SkipImageOnly", StringComparison.OrdinalIgnoreCase))
                {
                    // Claim words inside an image-only drawing zone so adjacent zones never duplicate its text
                    for (int i = 0; i < words.Count; i++)
                    {
                        var w = words[i];
                        double cx = (w.Left + w.Right) / 2.0;
                        double cy = (w.Bottom + w.Top) / 2.0;
                        if (cx >= xMin - 1.5 && cx <= xMax + 1.5 && cy >= yBotPdf - 1.5 && cy <= yTopPdf + 1.5)
                            usedWordIndices.Add(i);
                    }
                    continue;
                }

                if (pref.Equals("PaddleOCR", StringComparison.OrdinalIgnoreCase) &&
                    paddleService != null && !string.IsNullOrWhiteSpace(pdfFilePath))
                {
                    var zoneBox = new ExcludedPdfImageRegion(xMin, yBotPdf, Math.Max(1.0, xMax - xMin), Math.Max(1.0, yTopPdf - yBotPdf), pageWidthPt, pageHeightPt);
                    var ocrRes = await paddleService.ExtractZoneAsync(pdfFilePath, oneBasedPageNumber - 1, zoneBox, cancellationToken);
                    if (ocrRes.Success && ocrRes.TableRows.Count > 0)
                    {
                        for (int i = 0; i < words.Count; i++)
                        {
                            var w = words[i];
                            double cx = (w.Left + w.Right) / 2.0;
                            double cy = (w.Bottom + w.Top) / 2.0;
                            if (cx >= xMin - 1.5 && cx <= xMax + 1.5 && cy >= yBotPdf - 1.5 && cy <= yTopPdf + 1.5)
                                usedWordIndices.Add(i);
                        }
                        int cols = ocrRes.TableRows.Max(r => r.Count);
                        var zRows = ocrRes.TableRows
                            .Select((r, idx) => new ZoneRow(yTopPdf - idx * 10.0, r))
                            .ToList();
                        zoneExtractions.Add(new ZoneExtractionResult(cols, zRows));
                        continue;
                    }
                }

                IReadOnlyList<PdfPigStrikethroughService.WordBox> sourceWords = words;
                HashSet<int> zoneUsedSet = usedWordIndices;
                if (pref.Equals("Poppler", StringComparison.OrdinalIgnoreCase) && popplerWords is { Count: > 0 })
                {
                    sourceWords = popplerWords;
                    zoneUsedSet = new HashSet<int>();
                }
                else if (pref.Equals("JavaPdfBox", StringComparison.OrdinalIgnoreCase) && javaWords is { Count: > 0 })
                {
                    sourceWords = javaWords;
                    zoneUsedSet = new HashSet<int>();
                }

                var zr = ExtractZoneRows(pageWidthPt, pageHeightPt, sourceWords, z, zoneUsedSet);
                if (zr.Rows.Count > 0)
                {
                    zoneExtractions.Add(zr);
                    if (!ReferenceEquals(sourceWords, words))
                    {
                        for (int i = 0; i < words.Count; i++)
                        {
                            var w = words[i];
                            double cx = (w.Left + w.Right) / 2.0;
                            double cy = (w.Bottom + w.Top) / 2.0;
                            if (cx >= xMin - 1.5 && cx <= xMax + 1.5 && cy >= yBotPdf - 1.5 && cy <= yTopPdf + 1.5)
                                usedWordIndices.Add(i);
                        }
                    }
                }
            }

            if (zoneExtractions.Count == 0) continue;
            if (zoneExtractions.Count == 1)
                tableRows.AddRange(zoneExtractions[0].Rows.Select(r => r.Cells));
            else
                tableRows.AddRange(MergeSideBySideBandRows(zoneExtractions));
        }

        if (tableRows.Count == 0)
            return (false, tableRows, string.Empty);

        int maxCols = tableRows.Max(r => r.Count);
        foreach (var row in tableRows)
        {
            while (row.Count < maxCols) row.Add(string.Empty);
        }

        var sb = new StringBuilder();
        foreach (var row in tableRows)
        {
            int lastNonEmpty = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (lastNonEmpty >= 0) sb.AppendLine(string.Join(" | ", row.Take(lastNonEmpty + 1)));
        }
        var content = sb.ToString().Trim();
        return (!string.IsNullOrWhiteSpace(content), tableRows, content);
    }

    public static bool ExtractPageWithTemplate(
        double pageWidthPt,
        double pageHeightPt,
        IReadOnlyList<PdfPigStrikethroughService.WordBox> words,
        VendorTemplate template,
        out List<List<string>> tableRows,
        out string content)
    {
        tableRows = new List<List<string>>();
        content = string.Empty;

        if (pageWidthPt <= 0 || pageHeightPt <= 0 || words.Count == 0)
            return false;

        var zones = template.GetZones()
            .Where(z => z.RightPct > z.LeftPct && z.BottomPct > z.TopPct)
            .OrderBy(z => z.TopPct)
            .ThenBy(z => z.LeftPct)
            .ToList();

        if (zones.Count == 0)
            return false;

        // Group side-by-side zones sharing >= 55% vertical overlap into horizontal bands so 2-panel datasheets align row-for-row.
        var bands = BuildHorizontalBands(zones);
        var usedWordIndices = new HashSet<int>();

        foreach (var band in bands)
        {
            var zoneExtractions = band
                .Select(z => ExtractZoneRows(pageWidthPt, pageHeightPt, words, z, usedWordIndices))
                .Where(zr => zr.Rows.Count > 0)
                .ToList();

            if (zoneExtractions.Count == 0) continue;

            if (zoneExtractions.Count == 1)
            {
                tableRows.AddRange(zoneExtractions[0].Rows.Select(r => r.Cells));
            }
            else
            {
                tableRows.AddRange(MergeSideBySideBandRows(zoneExtractions));
            }
        }

        if (tableRows.Count == 0)
            return false;

        int maxCols = tableRows.Max(r => r.Count);
        foreach (var row in tableRows)
        {
            while (row.Count < maxCols) row.Add(string.Empty);
        }

        var sb = new StringBuilder();
        foreach (var row in tableRows)
        {
            int lastNonEmpty = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (lastNonEmpty >= 0)
            {
                sb.AppendLine(string.Join(" | ", row.Take(lastNonEmpty + 1)));
            }
        }
        content = sb.ToString().Trim();
        return !string.IsNullOrWhiteSpace(content);
    }

    private sealed record ZoneRow(double CenterY, List<string> Cells);
    private sealed record ZoneExtractionResult(int ColCount, List<ZoneRow> Rows);

    private static List<List<TemplateZoneRule>> BuildHorizontalBands(List<TemplateZoneRule> sortedZones)
    {
        var bands = new List<List<TemplateZoneRule>>();
        foreach (var z in sortedZones)
        {
            var targetBand = bands.FirstOrDefault(b =>
            {
                double bTop = b.Min(x => x.TopPct);
                double bBot = b.Max(x => x.BottomPct);
                double overlap = Math.Min(bBot, z.BottomPct) - Math.Max(bTop, z.TopPct);
                double minH = Math.Min(bBot - bTop, z.BottomPct - z.TopPct);
                bool verticallyAligned = minH > 0 && (overlap / minH) >= 0.55;
                bool horizontallyDisjoint = b.All(x => z.LeftPct >= x.RightPct - 1.5 || x.LeftPct >= z.RightPct - 1.5);
                return verticallyAligned && horizontallyDisjoint;
            });

            if (targetBand != null)
            {
                targetBand.Add(z);
                targetBand.Sort((a, c) => a.LeftPct.CompareTo(c.LeftPct));
            }
            else
            {
                bands.Add(new List<TemplateZoneRule> { z });
            }
        }
        return bands;
    }

    private static ZoneExtractionResult ExtractZoneRows(
        double pageW,
        double pageH,
        IReadOnlyList<PdfPigStrikethroughService.WordBox> words,
        TemplateZoneRule zone,
        HashSet<int> usedWordIndices)
    {
        double xMin = (Math.Clamp(zone.LeftPct, 0, 100) / 100.0) * pageW;
        double xMax = (Math.Clamp(zone.RightPct, 0, 100) / 100.0) * pageW;
        double yTopPdf = pageH * (1.0 - Math.Clamp(zone.TopPct, 0, 100) / 100.0);
        double yBotPdf = pageH * (1.0 - Math.Clamp(zone.BottomPct, 0, 100) / 100.0);

        var zoneWords = new List<PdfPigStrikethroughService.WordBox>();
        for (int i = 0; i < words.Count; i++)
        {
            if (usedWordIndices.Contains(i)) continue;
            var w = words[i];
            double cx = (w.Left + w.Right) / 2.0;
            double cy = (w.Bottom + w.Top) / 2.0;
            if (cx >= xMin - 1.5 && cx <= xMax + 1.5 && cy >= yBotPdf - 1.5 && cy <= yTopPdf + 1.5)
            {
                zoneWords.Add(w);
                usedWordIndices.Add(i);
            }
        }

        if (zoneWords.Count == 0)
            return new ZoneExtractionResult(0, new List<ZoneRow>());

        double rowTol = Math.Clamp(zone.RowTolerancePt, 2.5, 18.0);
        var sorted = zoneWords
            .OrderByDescending(w => (w.Bottom + w.Top) / 2.0)
            .ThenBy(w => w.Left)
            .ToList();

        var lineGroups = new List<(double AvgY, List<PdfPigStrikethroughService.WordBox> Words)>();
        foreach (var w in sorted)
        {
            double cy = (w.Bottom + w.Top) / 2.0;
            if (lineGroups.Count > 0 && Math.Abs(cy - lineGroups[^1].AvgY) <= rowTol)
            {
                var g = lineGroups[^1];
                g.Words.Add(w);
                double newAvg = g.Words.Average(x => (x.Bottom + x.Top) / 2.0);
                lineGroups[^1] = (newAvg, g.Words);
            }
            else
            {
                lineGroups.Add((cy, new List<PdfPigStrikethroughService.WordBox> { w }));
            }
        }

        var boundaryPcts = VendorTemplate.ParseBoundaryPercentages(zone.ColumnBoundaryPcts);
        List<double> boundaryXs;
        if (boundaryPcts.Count > 0)
        {
            double zoneWidth = Math.Max(1.0, xMax - xMin);
            boundaryXs = boundaryPcts.Select(p => xMin + (p / 100.0) * zoneWidth).ToList();
        }
        else
        {
            boundaryXs = InferColumnBoundaries(lineGroups.Select(g => g.Words).ToList());
        }

        int colCount = boundaryXs.Count + 1;
        var zoneRows = new List<ZoneRow>(lineGroups.Count);

        foreach (var (avgY, lineWords) in lineGroups)
        {
            var buckets = Enumerable.Range(0, colCount).Select(_ => new List<PdfPigStrikethroughService.WordBox>()).ToList();
            foreach (var w in lineWords.OrderBy(x => x.Left))
            {
                double cx = (w.Left + w.Right) / 2.0;
                int colIdx = 0;
                while (colIdx < boundaryXs.Count && cx >= boundaryXs[colIdx])
                {
                    colIdx++;
                }
                buckets[colIdx].Add(w);
            }

            var cells = buckets
                .Select(b => b.Count == 0
                    ? string.Empty
                    : PdfPigStrikethroughService.NormalizeCellText(
                        PdfPigStrikethroughService.MergeAdjacentStruckMarkdown(
                            string.Join(" ", b.OrderBy(x => x.Left).Select(x => x.Text)))))
                .ToList();

            if (cells.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                zoneRows.Add(new ZoneRow(avgY, cells));
            }
        }

        return new ZoneExtractionResult(colCount, zoneRows);
    }

    private static List<double> InferColumnBoundaries(List<List<PdfPigStrikethroughService.WordBox>> lines)
    {
        var splitPoints = new List<double>();
        foreach (var line in lines)
        {
            var ordered = line.OrderBy(w => w.Left).ToList();
            for (int i = 1; i < ordered.Count; i++)
            {
                double gap = ordered[i].Left - ordered[i - 1].Right;
                double avgCharW = ordered[i].Text.Length > 0 ? ordered[i].Width / ordered[i].Text.Length : 4.5;
                if (gap > Math.Max(11.0, avgCharW * 2.4))
                {
                    splitPoints.Add((ordered[i - 1].Right + ordered[i].Left) / 2.0);
                }
            }
        }

        if (splitPoints.Count == 0) return new List<double>();

        splitPoints.Sort();
        var merged = new List<double>();
        double anchor = splitPoints[0];
        double sum = splitPoints[0];
        int count = 1;

        for (int i = 1; i < splitPoints.Count; i++)
        {
            if (splitPoints[i] - anchor <= 14.0)
            {
                sum += splitPoints[i];
                count++;
            }
            else
            {
                merged.Add(sum / count);
                anchor = splitPoints[i];
                sum = splitPoints[i];
                count = 1;
            }
        }
        merged.Add(sum / count);
        return merged;
    }

    private static List<List<string>> MergeSideBySideBandRows(List<ZoneExtractionResult> zones)
    {
        var anchors = zones
            .SelectMany(z => z.Rows.Select(r => r.CenterY))
            .OrderByDescending(y => y)
            .ToList();

        var mergedYs = new List<double>();
        foreach (var y in anchors)
        {
            if (mergedYs.Count == 0 || Math.Abs(mergedYs[^1] - y) > 6.0)
            {
                mergedYs.Add(y);
            }
        }

        var result = new List<List<string>>(mergedYs.Count);
        var usedPerZone = zones.Select(_ => new HashSet<int>()).ToList();

        foreach (var rowY in mergedYs)
        {
            var combinedRow = new List<string>();
            for (int zIdx = 0; zIdx < zones.Count; zIdx++)
            {
                var z = zones[zIdx];
                int bestIdx = -1;
                double bestDiff = 6.5;
                for (int rIdx = 0; rIdx < z.Rows.Count; rIdx++)
                {
                    if (usedPerZone[zIdx].Contains(rIdx)) continue;
                    double diff = Math.Abs(z.Rows[rIdx].CenterY - rowY);
                    if (diff <= bestDiff)
                    {
                        bestDiff = diff;
                        bestIdx = rIdx;
                    }
                }

                if (bestIdx >= 0)
                {
                    usedPerZone[zIdx].Add(bestIdx);
                    combinedRow.AddRange(z.Rows[bestIdx].Cells);
                }
                else
                {
                    combinedRow.AddRange(Enumerable.Repeat(string.Empty, z.ColCount));
                }
            }
            result.Add(combinedRow);
        }

        return result;
    }
}
