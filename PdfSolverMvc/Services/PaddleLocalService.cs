using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using OpenCvSharp;
using PDFtoImage;
using Sdcb.PaddleInference;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models.Local;
using SkiaSharp;

namespace PdfSolverMvc.Services;

// 100% offline OCR + SLANet table structure recognition + pixel strikethrough detector.
public sealed class PaddleLocalService : IPaddleLocalService, IDisposable
{
    private readonly ILogger<PaddleLocalService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PaddleOcrAll? _ocr;
    private PaddleOcrTableRecognizer? _tableRec;
    private bool _disposed;

    private static readonly Regex RowRegex = new(@"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex CellRegex = new(@"<(td|th)\b([^>]*)>(.*?)</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex ColSpanRegex = new(@"colspan\s*=\s*[""']?(\d+)[""']?", RegexOptions.IgnoreCase);
    private static readonly Regex TagStripRegex = new(@"<[^>]+>", RegexOptions.Singleline);

    public PaddleLocalService(ILogger<PaddleLocalService> logger)
    {
        _logger = logger;
    }

    public async Task<PaddlePageExtractionResult> ExtractPageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
        {
            return new PaddlePageExtractionResult(false, string.Empty, new(), 0f, "Scanned (Missing File)", "PDF file not found.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureInitialized();

            using var pdfStream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
            using var bitmap = Conversion.ToImage(pdfStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: 250));
            SKBitmap workingBitmap = bitmap;
            SKBitmap? upscaledBitmap = null;

            if (bitmap.Width < 1500)
            {
                using var upscaleStream = File.OpenRead(pdfFilePath);
                upscaledBitmap = Conversion.ToImage(upscaleStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: 330));
                workingBitmap = upscaledBitmap;
            }
#pragma warning restore CA1416

            try
            {
                using var pre = OpenCvVerificationService.PreprocessScanForOcr(workingBitmap);
                using var tableEncoded = pre.DeskewedBitmap.Encode(SKEncodedImageFormat.Png, 95);
                using var tableMat = Cv2.ImDecode(tableEncoded.ToArray(), ImreadModes.Color);
                using var ocrEncoded = pre.StrikeCleanedOcrBitmap.Encode(SKEncodedImageFormat.Png, 95);
                using var ocrMat = Cv2.ImDecode(ocrEncoded.ToArray(), ImreadModes.Color);

                if (tableMat.Empty() || ocrMat.Empty())
                {
                    return new PaddlePageExtractionResult(false, string.Empty, new(), 0f, "Scanned (Empty)", "Rendered page image was empty.");
                }

                var ocrResult = _ocr!.Run(ocrMat);
                if (ocrResult.Regions.Length == 0)
                {
                    return new PaddlePageExtractionResult(false, string.Empty, new(), 0f, "Scanned (Empty)", "PaddleOCR detected 0 text regions.");
                }

                float avgConf = ocrResult.Regions.Average(r => r.Score);
                var markedResult = MarkStruckRegions(ocrResult, pre.DeskewedBitmap, pre.StrikePixelRects);

                TableDetectionResult? tableResult = null;
                List<List<string>> slanetRows = new();
                try
                {
                    tableResult = _tableRec!.Run(tableMat);
                    if (tableResult.StructureBoxes.Count > 0)
                    {
                        var html = tableResult.RebuildTable(markedResult);
                        slanetRows = ParseHtmlTableRows(html);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "SLANet table recognizer fallback to coordinate grid on page {Page}", zeroBasedPageIndex + 1);
                }

                var (rows, modeName) = CombineTableAndOuterRegions(markedResult, tableResult, slanetRows);
                PdfPigStrikethroughService.ApplyRowLevelConsistency(rows);

                var normalizedRows = rows
                    .Select(r => r.Select(c => PdfPigStrikethroughService.NormalizeCellText(c)).ToList())
                    .Where(r => r.Any(c => !string.IsNullOrWhiteSpace(c)))
                    .ToList();

                PadRowsToUniformWidth(normalizedRows);

                var sb = new StringBuilder();
                foreach (var row in normalizedRows)
                {
                    int last = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
                    if (last >= 0) sb.AppendLine(string.Join(" | ", row.Take(last + 1)));
                }

                var text = sb.ToString().Trim();
                var cvInfo = pre.AppliedDeskew || pre.ColoredStrikesRemoved > 0 || pre.DarkStrikesRemoved > 0
                    ? $" + OpenCvSharp4(deskew={(pre.AppliedDeskew ? $"{pre.SkewAngleDegrees:0.1}°" : "0°")}, strikesCleaned={pre.ColoredStrikesRemoved + pre.DarkStrikesRemoved})"
                    : " + OpenCvSharp4";
                return new PaddlePageExtractionResult(
                    !string.IsNullOrWhiteSpace(text),
                    text,
                    normalizedRows,
                    avgConf,
                    modeName,
                    $"Extracted locally via {modeName}{cvInfo} (Conf={avgConf:P0}, Regions={markedResult.Regions.Length}).");
            }
            finally
            {
                upscaledBitmap?.Dispose();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Local PaddleOCR extraction failed on page {Page}", zeroBasedPageIndex + 1);
            return new PaddlePageExtractionResult(false, string.Empty, new(), 0f, "Scanned (Paddle Error)", $"Local PaddleOCR failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private void EnsureInitialized()
    {
        if (_ocr == null)
        {
            _ocr = new PaddleOcrAll(LocalFullModels.EnglishV5, PaddleDevice.PlatformDefault)
            {
                AllowRotateDetection = false,
                Enable180Classification = false
            };
            _ocr.Detector.MaxSize = 3200;
            _ocr.Detector.UnclipRatio = 1.8f;
        }

        _tableRec ??= new PaddleOcrTableRecognizer(LocalTableRecognitionModel.EnglishMobileV2_SLANET, PaddleDevice.PlatformDefault);
    }

    internal static PaddleOcrResult MarkStruckRegions(
        PaddleOcrResult ocrResult,
        SKBitmap bitmap,
        IReadOnlyList<Rect>? extraStrikeRects = null)
    {
        var marked = new PaddleOcrResultRegion[ocrResult.Regions.Length];
        for (int i = 0; i < ocrResult.Regions.Length; i++)
        {
            var r = ocrResult.Regions[i];
            var text = PdfPigStrikethroughService.NormalizeCellText(r.Text);
            if (!string.IsNullOrWhiteSpace(text) && text.Any(char.IsLetterOrDigit) && !text.Contains("~~"))
            {
                var box = r.Rect.BoundingRect();
                bool struckByOpenCv = false;
                if (extraStrikeRects is { Count: > 0 } && box.Width > 0 && box.Height > 0)
                {
                    double midBot = box.Y + box.Height * 0.15;
                    double midTop = box.Y + box.Height * 0.85;
                    foreach (var sr in extraStrikeRects)
                    {
                        double srMidY = (sr.Top + sr.Bottom) / 2.0;
                        if (srMidY < midBot || srMidY > midTop) continue;
                        double overlap = Math.Max(0.0, Math.Min(sr.Right, box.Right) - Math.Max(sr.Left, box.Left));
                        if (overlap >= box.Width * 0.50)
                        {
                            struckByOpenCv = true;
                            break;
                        }
                    }
                }

                if (struckByOpenCv || HasHorizontalStrikeInBitmap(bitmap, box.X, box.Y, box.Width, box.Height))
                {
                    text = $"~~{text}~~";
                }
            }
            marked[i] = new PaddleOcrResultRegion(r.Rect, text, r.Score, r.Chars);
        }

        return new PaddleOcrResult(marked);
    }

    internal static bool HasHorizontalStrikeInBitmap(SKBitmap bmp, int x, int y, int width, int height)
    {
        int x1 = Math.Clamp(x, 0, bmp.Width - 1);
        int x2 = Math.Clamp(x + width, 0, bmp.Width - 1);
        int y1 = Math.Clamp(y, 0, bmp.Height - 1);
        int y2 = Math.Clamp(y + height, 0, bmp.Height - 1);
        int w = x2 - x1;
        int h = y2 - y1;
        if (w < 12 || h < 6) return false;

        int midTop = y1 + (int)Math.Floor(h * 0.28);
        int midBot = y1 + (int)Math.Ceiling(h * 0.72);
        if (midBot <= midTop) return false;

        for (int row = midTop; row <= midBot; row++)
        {
            int dark = 0;
            for (int col = x1; col <= x2; col++)
            {
                var px = bmp.GetPixel(col, row);
                int luma = (px.Red * 299 + px.Green * 587 + px.Blue * 114) / 1000;
                if (luma < 155) dark++;
            }

            if (dark >= w * 0.62)
            {
                return true;
            }
        }

        return false;
    }

    private static (List<List<string>> Rows, string ModeLabel) CombineTableAndOuterRegions(
        PaddleOcrResult ocrResult,
        TableDetectionResult? tableResult,
        List<List<string>> slanetRows)
    {
        if (slanetRows.Count >= 2 && slanetRows.Max(r => r.Count) >= 2 && tableResult is { StructureBoxes.Count: > 0 })
        {
            double totalTokens = CountTokens(ocrResult.Regions.Select(r => r.Text));
            double tableTokens = CountTokens(slanetRows.SelectMany(r => r));
            if (totalTokens > 0 && tableTokens / totalTokens >= 0.85)
            {
                return (slanetRows, "PaddleOCR (SLANet Table)");
            }

            // Include non-table headers/notes strictly above or below the detected table bounds
            int tTop = tableResult.StructureBoxes.Min(b => b.Rect.Top);
            int tBot = tableResult.StructureBoxes.Max(b => b.Rect.Bottom);

            var aboveRegions = ocrResult.Regions.Where(r => r.Rect.Center.Y < tTop - 4).ToList();
            var belowRegions = ocrResult.Regions.Where(r => r.Rect.Center.Y > tBot + 4).ToList();

            var combined = new List<List<string>>();
            if (aboveRegions.Count > 0) combined.AddRange(BuildCoordinateGridFromRegions(aboveRegions));
            combined.AddRange(slanetRows);
            if (belowRegions.Count > 0) combined.AddRange(BuildCoordinateGridFromRegions(belowRegions));

            double combinedTokens = CountTokens(combined.SelectMany(r => r));
            if (totalTokens > 0 && combinedTokens / totalTokens >= 0.85)
            {
                return (combined, "PaddleOCR (Hybrid Table)");
            }
        }

        return (BuildCoordinateGridFromRegions(ocrResult.Regions), "PaddleOCR (Grid)");
    }

    internal static List<List<string>> ParseHtmlTableRows(string? html)
    {
        var rows = new List<List<string>>();
        if (string.IsNullOrWhiteSpace(html)) return rows;

        foreach (Match tr in RowRegex.Matches(html))
        {
            var row = new List<string>();
            foreach (Match td in CellRegex.Matches(tr.Groups[1].Value))
            {
                var attrs = td.Groups[2].Value;
                var inner = TagStripRegex.Replace(td.Groups[3].Value, " ");
                var clean = Regex.Replace(WebUtility.HtmlDecode(inner), @"\s+", " ").Trim();
                row.Add(clean);

                var spanMatch = ColSpanRegex.Match(attrs);
                if (spanMatch.Success && int.TryParse(spanMatch.Groups[1].Value, out int span) && span > 1)
                {
                    for (int k = 1; k < Math.Min(span, 12); k++) row.Add(string.Empty);
                }
            }

            if (row.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                rows.Add(row);
            }
        }

        PadRowsToUniformWidth(rows);
        return rows;
    }

    internal static List<List<string>> BuildCoordinateGridFromRegions(IEnumerable<PaddleOcrResultRegion> regions)
    {
        var items = regions
            .Where(r => !string.IsNullOrWhiteSpace(r.Text))
            .Select(r =>
            {
                var box = r.Rect.BoundingRect();
                return new RegionBox(box.Left, box.Right, box.Top, box.Bottom, Math.Max(6, box.Height), r.Text.Trim());
            })
            .OrderBy(b => b.Top)
            .ThenBy(b => b.Left)
            .ToList();

        if (items.Count == 0) return new List<List<string>>();

        var heights = items.Select(i => (double)i.Height).OrderBy(h => h).ToList();
        double medianH = heights[heights.Count / 2];
        double yTolerance = Math.Max(6.0, medianH * 0.55);

        // Group into horizontal text rows
        var groupedRows = new List<List<RegionBox>>();
        foreach (var item in items)
        {
            if (groupedRows.Count == 0)
            {
                groupedRows.Add(new List<RegionBox> { item });
                continue;
            }

            var lastRow = groupedRows[^1];
            double rowMidY = lastRow.Average(x => (x.Top + x.Bottom) / 2.0);
            double itemMidY = (item.Top + item.Bottom) / 2.0;
            if (Math.Abs(itemMidY - rowMidY) <= yTolerance)
            {
                lastRow.Add(item);
            }
            else
            {
                groupedRows.Add(new List<RegionBox> { item });
            }
        }

        // Cluster X-start positions into table columns
        var colCenters = new List<double>();
        double xTolerance = Math.Max(18.0, medianH * 1.4);
        foreach (var item in items.OrderBy(i => i.Left))
        {
            int idx = -1;
            double bestDist = double.MaxValue;
            for (int c = 0; c < colCenters.Count; c++)
            {
                double dist = Math.Abs(item.Left - colCenters[c]);
                if (dist <= xTolerance && dist < bestDist)
                {
                    bestDist = dist;
                    idx = c;
                }
            }

            if (idx < 0)
            {
                colCenters.Add(item.Left);
            }
        }
        colCenters.Sort();

        var table = new List<List<string>>();
        foreach (var row in groupedRows)
        {
            var ordered = row.OrderBy(r => r.Left).ToList();
            if (colCenters.Count <= 1)
            {
                table.Add(new List<string> { string.Join(" ", ordered.Select(r => r.Text)) });
                continue;
            }

            var cells = Enumerable.Repeat(string.Empty, colCenters.Count).ToList();
            foreach (var r in ordered)
            {
                int bestCol = 0;
                double bestDist = double.MaxValue;
                for (int c = 0; c < colCenters.Count; c++)
                {
                    double dist = Math.Abs(r.Left - colCenters[c]);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestCol = c;
                    }
                }

                cells[bestCol] = string.IsNullOrWhiteSpace(cells[bestCol])
                    ? r.Text
                    : $"{cells[bestCol]} {r.Text}";
            }

            if (cells.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                table.Add(cells);
            }
        }

        return table;
    }

    private static double CountTokens(IEnumerable<string> texts)
    {
        int count = 0;
        foreach (var t in texts)
        {
            if (string.IsNullOrWhiteSpace(t)) continue;
            count += t.Replace("~~", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        }
        return count;
    }

    private static void PadRowsToUniformWidth(List<List<string>> rows)
    {
        if (rows.Count == 0) return;
        int maxCols = rows.Max(r => r.Count);
        foreach (var row in rows)
        {
            while (row.Count < maxCols) row.Add(string.Empty);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tableRec?.Dispose();
        _ocr?.Dispose();
        _gate.Dispose();
    }

    private sealed record RegionBox(int Left, int Right, int Top, int Bottom, int Height, string Text);
}
