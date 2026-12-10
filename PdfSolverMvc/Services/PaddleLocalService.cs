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
    private readonly TesseractService _tesseractService;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PaddleOcrAll? _ocr;
    private PaddleOcrTableRecognizer? _tableRec;
    private bool _disposed;

    private static readonly Regex RowRegex = new(@"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex CellRegex = new(@"<(td|th)\b([^>]*)>(.*?)</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex ColSpanRegex = new(@"colspan\s*=\s*[""']?(\d+)[""']?", RegexOptions.IgnoreCase);
    private static readonly Regex TagStripRegex = new(@"<[^>]+>", RegexOptions.Singleline);
    private static readonly Regex NumericWithOCharsRegex = new(@"^[+\-±]?(?=[0-9O,\.]*\d)[0-9O,\.]+(?:%|mm|kg|M|KNm?|KN)?$", RegexOptions.Compiled);
    private static readonly Regex ValueHeaderORegex = new(@"(?<=\bVALUE\s*\()O(?=\))", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public PaddleLocalService(
        ILogger<PaddleLocalService> logger,
        TesseractService? tesseractService = null)
    {
        _logger = logger;
        _tesseractService = tesseractService ?? new TesseractService();
    }

    public Task<PaddlePageExtractionResult> ExtractPageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        CancellationToken cancellationToken = default) =>
        ExtractPageAsync(pdfFilePath, zeroBasedPageIndex, excludedRegions: null, cancellationToken);

    public async Task<PaddlePageExtractionResult> ExtractPageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        IReadOnlyList<ExcludedPdfImageRegion>? excludedRegions,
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

            bool isHugeCadSheet = excludedRegions is { Count: > 0 } &&
                Math.Max(excludedRegions[0].PageWidth, excludedRegions[0].PageHeight) > 1200.0;
            int initialDpi = isHugeCadSheet ? 225 : 250;

            using var pdfStream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
            using var bitmap = Conversion.ToImage(pdfStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: initialDpi));
            SKBitmap workingBitmap = bitmap;
            SKBitmap? upscaledBitmap = null;

            if (!isHugeCadSheet && bitmap.Width < 1500 && bitmap.Height < 2200)
            {
                using var upscaleStream = File.OpenRead(pdfFilePath);
                upscaledBitmap = Conversion.ToImage(upscaleStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: 330));
                workingBitmap = upscaledBitmap;
            }
#pragma warning restore CA1416

            try
            {
                if (excludedRegions is { Count: > 0 })
                {
                    MaskExcludedRegionsOnBitmap(workingBitmap, excludedRegions);
                }

                // Giant engineering CAD drawings (>3400px, e.g. A1/A0 sheets): crop unmasked content panels cleanly at crisp DPI
                if (workingBitmap.Width > 3400 || workingBitmap.Height > 3400)
                {
                    return await ExtractLargeBitmapByPanelsAsync(workingBitmap, zeroBasedPageIndex, cancellationToken);
                }

                if (excludedRegions is { Count: > 0 } && !HasSignificantInk(workingBitmap))
                {
                    return new PaddlePageExtractionResult(
                        false,
                        string.Empty,
                        new(),
                        0f,
                        "OCR Skipped (Image Only)",
                        "All visual content on this page was already captured as image(s).");
                }

                return await ExtractSingleBitmapOcrAsync(workingBitmap, zeroBasedPageIndex, cancellationToken);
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

    public async Task<PaddlePageExtractionResult> ExtractZoneAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        ExcludedPdfImageRegion targetZone,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath) ||
            targetZone.PageWidth <= 0 || targetZone.PageHeight <= 0 ||
            targetZone.BoundsWidth <= 0 || targetZone.BoundsHeight <= 0)
        {
            return new PaddlePageExtractionResult(false, string.Empty, new(), 0f, "OCR Zone Skipped", "Invalid zone coordinates.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureInitialized();
            using var pdfStream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
            using var bitmap = Conversion.ToImage(pdfStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: 260));
#pragma warning restore CA1416

            double sx = bitmap.Width / targetZone.PageWidth;
            double sy = bitmap.Height / targetZone.PageHeight;
            int left = Math.Clamp((int)Math.Floor(targetZone.BoundsLeft * sx), 0, Math.Max(0, bitmap.Width - 1));
            int right = Math.Clamp((int)Math.Ceiling((targetZone.BoundsLeft + targetZone.BoundsWidth) * sx), left + 1, bitmap.Width);
            int top = Math.Clamp((int)Math.Floor((targetZone.PageHeight - (targetZone.BoundsBottom + targetZone.BoundsHeight)) * sy), 0, Math.Max(0, bitmap.Height - 1));
            int bottom = Math.Clamp((int)Math.Ceiling((targetZone.PageHeight - targetZone.BoundsBottom) * sy), top + 1, bitmap.Height);
            int cropW = right - left;
            int cropH = bottom - top;
            if (cropW < 12 || cropH < 12)
                return new PaddlePageExtractionResult(false, string.Empty, new(), 0f, "OCR Zone Empty");

            using var zoneBmp = new SKBitmap(cropW, cropH);
            using (var canvas = new SKCanvas(zoneBmp))
            {
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(bitmap, new SKRectI(left, top, right, bottom), new SKRect(0, 0, cropW, cropH));
            }

            if (!HasSignificantInk(zoneBmp))
                return new PaddlePageExtractionResult(false, string.Empty, new(), 0f, "OCR Zone Empty");

            return await ExtractSingleBitmapOcrAsync(zoneBmp, zeroBasedPageIndex, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Zone OCR failed on page {Page}", zeroBasedPageIndex + 1);
            return new PaddlePageExtractionResult(false, string.Empty, new(), 0f, "OCR Zone Error", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PaddlePageExtractionResult> ExtractSingleBitmapOcrAsync(
        SKBitmap workingBitmap,
        int zeroBasedPageIndex,
        CancellationToken cancellationToken)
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

        // Cross-vote ambiguous / low-confidence OCR tokens with C++ Tesseract 5.x when available
        bool hasLowConfOrAmbiguous = _tesseractService.IsAvailable &&
                                     ocrResult.Regions.Length >= 2 &&
                                     ocrResult.Regions.Any(r =>
                                         r.Score < 0.91f ||
                                         Regex.IsMatch(r.Text ?? string.Empty, @"\d+O|O\d+|\([O0]\)"));
        bool usedTesseractVote = false;
        if (hasLowConfOrAmbiguous)
        {
            var tessWords = await _tesseractService.RecognizeWordsAsync(pre.StrikeCleanedOcrBitmap, cancellationToken);
            if (tessWords.Count > 0)
            {
                ocrResult = MergeWithTesseractVotes(ocrResult, tessWords, out usedTesseractVote);
            }
        }

        float avgConf = ocrResult.Regions.Average(r => r.Score);
        var markedResult = MarkStruckRegions(ocrResult, pre.DeskewedBitmap, pre.StrikePixelRects);

        List<List<string>> rows;
        string modeName;

        // First check deterministic OpenCV ruled-line cell slicing for bordered raster/CAD tables
        if (TryBuildOpenCvBorderedGrid(tableMat, markedResult.Regions, out var cvBorderedRows))
        {
            rows = cvBorderedRows;
            modeName = usedTesseractVote ? "PaddleOCR+Tesseract (OpenCV Grid)" : "PaddleOCR (OpenCV Grid)";
        }
        else
        {
            TableDetectionResult? tableResult = null;
            List<List<string>> slanetRows = new();
            bool runSlanet = workingBitmap.Height >= 120 &&
                             workingBitmap.Width >= 200 &&
                             ocrResult.Regions.Length >= 4;
            if (runSlanet)
            {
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
            }

            (rows, modeName) = CombineTableAndOuterRegions(markedResult, tableResult, slanetRows);
            if (usedTesseractVote) modeName += "+Tesseract";
        }

        PdfPigStrikethroughService.ApplyRowLevelConsistency(rows);

        var normalizedRows = rows
            .Select(r => r.Select(c => SanitizeEngineeringOcrText(PdfPigStrikethroughService.NormalizeCellText(c))).ToList())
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

    private async Task<PaddlePageExtractionResult> ExtractLargeBitmapByPanelsAsync(
        SKBitmap maskedSheet,
        int zeroBasedPageIndex,
        CancellationToken cancellationToken)
    {
        var panelRects = DetectUnmaskedPanelRects(maskedSheet);
        if (panelRects.Count == 0)
        {
            return new PaddlePageExtractionResult(
                false,
                string.Empty,
                new(),
                0f,
                "OCR Skipped (Image Only)",
                "All visual regions on this CAD sheet were captured as images.");
        }

        var combinedRows = new List<List<string>>();
        float confWeightedSum = 0f;
        int confSamples = 0;
        int panelSuccessCount = 0;

        foreach (var rect in panelRects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rect.Width < 50 || rect.Height < 25) continue;

            using var tileBmp = new SKBitmap(rect.Width, rect.Height);
            using (var canvas = new SKCanvas(tileBmp))
            {
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(
                    maskedSheet,
                    new SKRectI(rect.X, rect.Y, rect.Right, rect.Bottom),
                    new SKRect(0, 0, rect.Width, rect.Height));
            }

            if (!HasSignificantInk(tileBmp)) continue;

            var tileRes = await ExtractSingleBitmapOcrAsync(tileBmp, zeroBasedPageIndex, cancellationToken);
            if (!tileRes.Success || tileRes.TableRows.Count == 0) continue;

            combinedRows.AddRange(tileRes.TableRows);
            if (!float.IsNaN(tileRes.AverageConfidence) && !float.IsInfinity(tileRes.AverageConfidence))
            {
                confWeightedSum += tileRes.AverageConfidence;
                confSamples++;
            }
            panelSuccessCount++;
        }

        if (combinedRows.Count == 0)
        {
            return new PaddlePageExtractionResult(
                false,
                string.Empty,
                new(),
                0f,
                "OCR Skipped (Image Only)",
                "No remaining unmasked text/table regions detected.");
        }

        PadRowsToUniformWidth(combinedRows);
        var sb = new StringBuilder();
        foreach (var row in combinedRows)
        {
            int last = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (last >= 0) sb.AppendLine(string.Join(" | ", row.Take(last + 1)));
        }

        var text = sb.ToString().Trim();
        float avgConf = confSamples > 0 ? confWeightedSum / confSamples : 0f;
        return new PaddlePageExtractionResult(
            !string.IsNullOrWhiteSpace(text),
            text,
            combinedRows,
            avgConf,
            $"PaddleOCR ({panelSuccessCount} CAD Panels)",
            $"Extracted {panelSuccessCount} unmasked CAD table/note panels via PaddleOCR + OpenCvSharp4 (Conf={avgConf:P0}); excluded image areas skipped.");
    }

    internal static void MaskExcludedRegionsOnBitmap(
        SKBitmap bmp,
        IReadOnlyList<ExcludedPdfImageRegion> regions)
    {
        if (regions == null || regions.Count == 0 || bmp.Width <= 0 || bmp.Height <= 0) return;

        bool hasLargeRegion = regions.Any(r =>
            r.PageWidth > 0 && r.PageHeight > 0 &&
            r.BoundsWidth > r.PageWidth * 0.25 &&
            r.BoundsHeight > r.PageHeight * 0.25);
        using var originalCopy = hasLargeRegion ? bmp.Copy() : null;
        var largeMasks = new List<SKRect>();

        using var canvas = new SKCanvas(bmp);
        using var whitePaint = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Fill
        };

        foreach (var r in regions)
        {
            if (r.PageWidth <= 0 || r.PageHeight <= 0 || r.BoundsWidth <= 0 || r.BoundsHeight <= 0) continue;
            double sx = bmp.Width / r.PageWidth;
            double sy = bmp.Height / r.PageHeight;

            float left = Math.Clamp((float)Math.Floor(r.BoundsLeft * sx) - 2f, 0f, bmp.Width);
            float right = Math.Clamp((float)Math.Ceiling((r.BoundsLeft + r.BoundsWidth) * sx) + 2f, 0f, bmp.Width);
            float top = Math.Clamp((float)Math.Floor((r.PageHeight - (r.BoundsBottom + r.BoundsHeight)) * sy) - 2f, 0f, bmp.Height);
            float bottom = Math.Clamp((float)Math.Ceiling((r.PageHeight - r.BoundsBottom) * sy) + 2f, 0f, bmp.Height);

            if (right > left + 1f && bottom > top + 1f)
            {
                var rect = new SKRect(left, top, right, bottom);
                canvas.DrawRect(rect, whitePaint);
                if (originalCopy != null &&
                    r.BoundsWidth > r.PageWidth * 0.25 &&
                    r.BoundsHeight > r.PageHeight * 0.25)
                {
                    largeMasks.Add(rect);
                }
            }
        }

        if (originalCopy != null && largeMasks.Count > 0)
        {
            RestoreExternalComponentsFromLargeMasks(canvas, originalCopy, largeMasks);
        }
    }

    // Restores protruding parts of independent neighboring tables/blocks whose components sit mostly (>55%) outside a large CAD figure mask.
    private static void RestoreExternalComponentsFromLargeMasks(
        SKCanvas canvas,
        SKBitmap originalBmp,
        List<SKRect> largeMasks)
    {
        using var encoded = originalBmp.Encode(SKEncodedImageFormat.Png, 85);
        using var src = Cv2.ImDecode(encoded.ToArray(), ImreadModes.Grayscale);
        if (src.Empty()) return;

        const double scale = 0.25;
        using var small = new Mat();
        Cv2.Resize(src, small, new Size(Math.Max(16, (int)(src.Width * scale)), Math.Max(16, (int)(src.Height * scale))), 0, 0, InterpolationFlags.Area);

        using var ink = new Mat();
        Cv2.Threshold(small, ink, 215, 255, ThresholdTypes.BinaryInv);

        // Strip sheet-spanning outer border lines so unrelated tables aren't bridged to CAD drawings via the frame
        int longW = Math.Max(40, (int)(small.Width * 0.55));
        int longH = Math.Max(40, (int)(small.Height * 0.55));
        using (var hk = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(longW, 1)))
        using (var vk = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, longH)))
        using (var hLines = new Mat())
        using (var vLines = new Mat())
        using (var frameLines = new Mat())
        {
            Cv2.MorphologyEx(ink, hLines, MorphTypes.Open, hk);
            Cv2.MorphologyEx(ink, vLines, MorphTypes.Open, vk);
            Cv2.BitwiseOr(hLines, vLines, frameLines);
            Cv2.BitwiseAnd(ink, ~frameLines, ink);
        }

        using var dilKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(9, 5));
        using var dilated = new Mat();
        Cv2.Dilate(ink, dilated, dilKernel);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int numLabels = Cv2.ConnectedComponentsWithStats(dilated, labels, stats, centroids);

        for (int c = 1; c < numLabels; c++)
        {
            int sx = stats.At<int>(c, (int)ConnectedComponentsTypes.Left);
            int sy = stats.At<int>(c, (int)ConnectedComponentsTypes.Top);
            int sw = stats.At<int>(c, (int)ConnectedComponentsTypes.Width);
            int sh = stats.At<int>(c, (int)ConnectedComponentsTypes.Height);
            int compAreaSmall = stats.At<int>(c, (int)ConnectedComponentsTypes.Area);
            if (compAreaSmall < 24 || sw < 16) continue;

            float fx = (float)Math.Floor(sx / scale);
            float fy = (float)Math.Floor(sy / scale);
            float fr = (float)Math.Ceiling((sx + sw) / scale);
            float fb = (float)Math.Ceiling((sy + sh) / scale);
            float compAreaFull = Math.Max(1f, (fr - fx) * (fb - fy));

            foreach (var m in largeMasks)
            {
                float ix = Math.Max(fx, m.Left);
                float iy = Math.Max(fy, m.Top);
                float ir = Math.Min(fr, m.Right);
                float ib = Math.Min(fb, m.Bottom);
                if (ir <= ix + 2f || ib <= iy + 2f) continue;

                float insideFrac = ((ir - ix) * (ib - iy)) / compAreaFull;
                bool extendsOut = fx < m.Left - 45f || fr > m.Right + 45f || fy < m.Top - 45f || fb > m.Bottom + 45f;
                if (insideFrac >= 0.45f || !extendsOut) continue;

                using var compMask = new Mat();
                Cv2.Compare(labels, new Scalar(c), compMask, CmpType.EQ);
                Cv2.FindContours(compMask, out var subContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
                foreach (var sc in subContours)
                {
                    var br = Cv2.BoundingRect(sc);
                    float bx = Math.Max(m.Left, (float)Math.Floor(br.X / scale) - 4f);
                    float by = Math.Max(m.Top, (float)Math.Floor(br.Y / scale) - 4f);
                    float bRight = Math.Min(m.Right, (float)Math.Ceiling((br.X + br.Width) / scale) + 4f);
                    float bBottom = Math.Min(m.Bottom, (float)Math.Ceiling((br.Y + br.Height) / scale) + 4f);
                    if (bRight > bx + 2f && bBottom > by + 2f)
                    {
                        var restoreRect = new SKRect(bx, by, bRight, bBottom);
                        canvas.DrawBitmap(originalBmp, restoreRect, restoreRect);
                    }
                }
            }
        }
    }

    private static bool HasSignificantInk(SKBitmap bmp)
    {
        int stepX = Math.Max(1, bmp.Width / 250);
        int stepY = Math.Max(1, bmp.Height / 250);
        int dark = 0;
        int sampled = 0;
        for (int y = 0; y < bmp.Height; y += stepY)
        {
            for (int x = 0; x < bmp.Width; x += stepX)
            {
                sampled++;
                var px = bmp.GetPixel(x, y);
                if ((px.Red * 299 + px.Green * 587 + px.Blue * 114) / 1000 < 200)
                {
                    dark++;
                    if (dark >= 8) return true;
                }
            }
        }
        return sampled > 0 && (dark / (double)sampled) >= 0.0005;
    }

    internal static List<Rect> DetectUnmaskedPanelRects(SKBitmap maskedSheet)
    {
        using var encoded = maskedSheet.Encode(SKEncodedImageFormat.Png, 85);
        using var src = Cv2.ImDecode(encoded.ToArray(), ImreadModes.Grayscale);
        if (src.Empty()) return new List<Rect>();

        // Work at ~0.25x scale (max ~1500px) so contour/morphology detection is instant (~15ms)
        const double scale = 0.25;
        using var small = new Mat();
        Cv2.Resize(src, small, new Size(Math.Max(16, (int)(src.Width * scale)), Math.Max(16, (int)(src.Height * scale))), 0, 0, InterpolationFlags.Area);

        using var ink = new Mat();
        Cv2.Threshold(small, ink, 215, 255, ThresholdTypes.BinaryInv);

        // Strip sheet-wide outer CAD drawing borders ONLY on the discovery mask so independent panels separate cleanly
        int mxLeft = Math.Max(2, (int)(small.Width * 0.018));
        int mxRight = Math.Max(2, (int)(small.Width * 0.018));
        int myTop = Math.Max(2, (int)(small.Height * 0.018));
        int myBot = Math.Max(2, (int)(small.Height * 0.018));

        int longW = Math.Max(40, (int)(small.Width * 0.55));
        int longH = Math.Max(40, (int)(small.Height * 0.55));
        using (var hk = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(longW, 1)))
        using (var vk = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, longH)))
        using (var hLines = new Mat())
        using (var vLines = new Mat())
        using (var frameLines = new Mat())
        {
            Cv2.MorphologyEx(ink, hLines, MorphTypes.Open, hk);
            Cv2.MorphologyEx(ink, vLines, MorphTypes.Open, vk);

            // Detect actual inner CAD double-frame border within outer 4% bands to exclude zone numbers (1..8 / A..H)
            int maxMarginX = (int)(small.Width * 0.04);
            int maxMarginY = (int)(small.Height * 0.04);
            for (int x = maxMarginX; x >= 1; x--)
            {
                if (Cv2.CountNonZero(vLines.Col(x)) >= small.Height * 0.45) { mxLeft = Math.Max(mxLeft, x + 2); break; }
            }
            for (int x = small.Width - maxMarginX; x < small.Width - 1; x++)
            {
                if (Cv2.CountNonZero(vLines.Col(x)) >= small.Height * 0.45) { mxRight = Math.Max(mxRight, (small.Width - x) + 2); break; }
            }
            for (int y = maxMarginY; y >= 1; y--)
            {
                if (Cv2.CountNonZero(hLines.Row(y)) >= small.Width * 0.45) { myTop = Math.Max(myTop, y + 2); break; }
            }
            for (int y = small.Height - maxMarginY; y < small.Height - 1; y++)
            {
                if (Cv2.CountNonZero(hLines.Row(y)) >= small.Width * 0.45) { myBot = Math.Max(myBot, (small.Height - y) + 2); break; }
            }

            Cv2.BitwiseOr(hLines, vLines, frameLines);
            Cv2.BitwiseAnd(ink, ~frameLines, ink);
        }

        // Ignore outer sheet-grid letters/numbers (A..H, 1..16) outside detected CAD inner frame
        Cv2.Rectangle(ink, new Rect(0, 0, small.Width, myTop), Scalar.All(0), -1);
        Cv2.Rectangle(ink, new Rect(0, Math.Max(0, small.Height - myBot), small.Width, myBot), Scalar.All(0), -1);
        Cv2.Rectangle(ink, new Rect(0, 0, mxLeft, small.Height), Scalar.All(0), -1);
        Cv2.Rectangle(ink, new Rect(Math.Max(0, small.Width - mxRight), 0, mxRight, small.Height), Scalar.All(0), -1);

        int dilW = Math.Clamp(small.Width / 85, 8, 20);
        int dilH = Math.Clamp(small.Height / 100, 6, 16);
        using var dilKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(dilW, dilH));
        using var dilated = new Mat();
        Cv2.Dilate(ink, dilated, dilKernel);

        Cv2.FindContours(dilated, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var rawRects = new List<Rect>();
        foreach (var c in contours)
        {
            var r = Cv2.BoundingRect(c);
            int fullX = Math.Clamp((int)Math.Floor(r.X / scale) - 12, 0, src.Width);
            int fullY = Math.Clamp((int)Math.Floor(r.Y / scale) - 12, 0, src.Height);
            int fullR = Math.Clamp((int)Math.Ceiling((r.X + r.Width) / scale) + 12, 0, src.Width);
            int fullB = Math.Clamp((int)Math.Ceiling((r.Y + r.Height) / scale) + 12, 0, src.Height);
            int w = fullR - fullX;
            int h = fullB - fullY;
            if (w < 110 || h < 45 || (w < 170 && h < 65)) continue;
            // Skip wide thin margin strips
            if (w > src.Width * 0.85 && h < src.Height * 0.04) continue;
            rawRects.Add(new Rect(fullX, fullY, w, h));
        }

        // Merge overlapping/nested or tightly adjacent panel rects cleanly (while keeping combined dims <= 2200px)
        var merged = rawRects.OrderByDescending(r => r.Width * r.Height).ToList();
        const int gapX = 52;
        const int gapY = 44;
        const int maxMergedDim = 2200;
        bool changed = true;
        while (changed && merged.Count > 1)
        {
            changed = false;
            for (int i = 0; i < merged.Count && !changed; i++)
            {
                for (int j = i + 1; j < merged.Count; j++)
                {
                    var a = merged[i];
                    var b = merged[j];
                    var inflatedA = new Rect(a.X - gapX, a.Y - gapY, a.Width + gapX * 2, a.Height + gapY * 2);
                    if (!inflatedA.IntersectsWith(b)) continue;

                    var u = a.Union(b);
                    if (u.Width <= maxMergedDim && u.Height <= maxMergedDim)
                    {
                        merged[i] = u;
                        merged.RemoveAt(j);
                        changed = true;
                        break;
                    }
                }
            }
        }

        // Split any oversized tile (>2600px in width or height) into sub-tiles <= 2400px so OCR detector MaxSize=3200 stays razor sharp
        var finalPanels = new List<Rect>();
        const int maxTileDim = 2400;
        foreach (var p in merged)
        {
            int cols = Math.Max(1, (int)Math.Ceiling(p.Width / (double)maxTileDim));
            int rows = Math.Max(1, (int)Math.Ceiling(p.Height / (double)maxTileDim));
            if (cols == 1 && rows == 1)
            {
                finalPanels.Add(p);
                continue;
            }
            int cw = (int)Math.Ceiling(p.Width / (double)cols);
            int rh = (int)Math.Ceiling(p.Height / (double)rows);
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int x = p.X + c * cw;
                    int y = p.Y + r * rh;
                    int w = Math.Min(cw, p.Right - x);
                    int h = Math.Min(rh, p.Bottom - y);
                    if (w >= 85 && h >= 36) finalPanels.Add(new Rect(x, y, w, h));
                }
            }
        }

        return finalPanels
            .OrderBy(r => r.Y / 180)
            .ThenBy(r => r.X)
            .ToList();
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

                bool allowPixelStrike = text.Trim().Length >= 2 && box.Width >= 22;
                if (struckByOpenCv || (allowPixelStrike && HasHorizontalStrikeInBitmap(bitmap, box.X, box.Y, box.Width, box.Height)))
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

    internal static string SanitizeEngineeringOcrText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;

        string s = ValueHeaderORegex.Replace(text, "0");
        bool hasStrike = s.StartsWith("~~", StringComparison.Ordinal) && s.EndsWith("~~", StringComparison.Ordinal) && s.Length > 4;
        string body = hasStrike ? s[2..^2] : s;

        var parts = body.Split(' ');
        for (int i = 0; i < parts.Length; i++)
        {
            var tok = parts[i];
            if (tok.Length >= 2 && tok.IndexOf('O') >= 0 && NumericWithOCharsRegex.IsMatch(tok))
            {
                parts[i] = tok.Replace('O', '0');
            }
        }
        var fixedBody = string.Join(" ", parts);
        return hasStrike ? $"~~{fixedBody}~~" : fixedBody;
    }

    private static PaddleOcrResult MergeWithTesseractVotes(
        PaddleOcrResult paddleResult,
        IReadOnlyList<TesseractService.TesseractWordBox> tessWords,
        out bool anyUpdated)
    {
        anyUpdated = false;
        if (tessWords.Count == 0 || paddleResult.Regions.Length == 0) return paddleResult;

        var updated = new PaddleOcrResultRegion[paddleResult.Regions.Length];
        for (int i = 0; i < paddleResult.Regions.Length; i++)
        {
            var reg = paddleResult.Regions[i];
            var rBox = reg.Rect.BoundingRect();
            var rawText = (reg.Text ?? string.Empty).Trim();

            var overlapping = tessWords
                .Where(tw =>
                {
                    int ix1 = Math.Max(rBox.Left, tw.Left);
                    int iy1 = Math.Max(rBox.Top, tw.Top);
                    int ix2 = Math.Min(rBox.Right, tw.Left + tw.Width);
                    int iy2 = Math.Min(rBox.Bottom, tw.Top + tw.Height);
                    if (ix2 <= ix1 || iy2 <= iy1) return false;
                    double inter = (ix2 - ix1) * (double)(iy2 - iy1);
                    double minA = Math.Max(1.0, Math.Min((double)rBox.Width * rBox.Height, (double)tw.Width * tw.Height));
                    return inter / minA >= 0.40;
                })
                .OrderBy(tw => tw.Left)
                .ToList();

            if (overlapping.Count == 1 && !string.IsNullOrWhiteSpace(rawText))
            {
                var tess = overlapping[0];
                bool ambiguousO = Regex.IsMatch(rawText, @"\d+O|O\d+|\(O\)") &&
                                  !Regex.IsMatch(tess.Text, @"\d+O|O\d+|\(O\)");
                bool tessHigherConf = reg.Score < 0.88f && tess.Confidence >= 0.82f &&
                                      Math.Abs(tess.Text.Length - rawText.Length) <= 2;
                if (ambiguousO || tessHigherConf)
                {
                    updated[i] = new PaddleOcrResultRegion(reg.Rect, tess.Text, Math.Max(reg.Score, tess.Confidence), reg.Chars);
                    anyUpdated = true;
                    continue;
                }
            }

            updated[i] = reg;
        }

        return new PaddleOcrResult(updated);
    }

    internal static bool TryBuildOpenCvBorderedGrid(
        Mat tableColorMat,
        IReadOnlyList<PaddleOcrResultRegion> regions,
        out List<List<string>> rows)
    {
        rows = new List<List<string>>();
        if (tableColorMat.Empty() || regions.Count < 4) return false;

        using var gray = new Mat();
        Cv2.CvtColor(tableColorMat, gray, ColorConversionCodes.BGR2GRAY);
        using var inv = new Mat();
        Cv2.Threshold(gray, inv, 205, 255, ThresholdTypes.BinaryInv);

        var inkBounds = Cv2.BoundingRect(inv);
        if (inkBounds.Width < 60 || inkBounds.Height < 30) return false;

        int w = inv.Width;
        int h = inv.Height;
        int hLen = Math.Max(40, inkBounds.Width / 8);
        int vLen = Math.Max(28, inkBounds.Height / 6);

        using var hk = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(hLen, 1));
        using var vk = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(1, vLen));
        using var hMat = new Mat();
        using var vMat = new Mat();
        Cv2.MorphologyEx(inv, hMat, MorphTypes.Open, hk);
        Cv2.MorphologyEx(inv, vMat, MorphTypes.Open, vk);

        int minRowPixels = Math.Max(50, (int)(inkBounds.Width * 0.25));
        int minColPixels = Math.Max(32, (int)(inkBounds.Height * 0.18));
        var rowCandidates = new List<double>();
        for (int y = inkBounds.Top; y < inkBounds.Bottom && y < h; y++)
        {
            if (Cv2.CountNonZero(hMat.Row(y)) >= minRowPixels) rowCandidates.Add(y);
        }
        var colCandidates = new List<double>();
        for (int x = inkBounds.Left; x < inkBounds.Right && x < w; x++)
        {
            if (Cv2.CountNonZero(vMat.Col(x)) >= minColPixels) colCandidates.Add(x);
        }

        static List<double> ClusterInts(List<double> vals, double tol)
        {
            var res = new List<double>();
            if (vals.Count == 0) return res;
            vals.Sort();
            double sum = vals[0];
            int cnt = 1;
            for (int i = 1; i < vals.Count; i++)
            {
                if (vals[i] - (sum / cnt) <= tol)
                {
                    sum += vals[i]; cnt++;
                }
                else
                {
                    res.Add(sum / cnt);
                    sum = vals[i]; cnt = 1;
                }
            }
            res.Add(sum / cnt);
            return res;
        }

        var rowYs = ClusterInts(rowCandidates, 5.0);
        var colXs = ClusterInts(colCandidates, 6.0);
        if (rowYs.Count < 3 || colXs.Count < 3) return false;

        double gLeft = colXs[0] - 6.0, gRight = colXs[^1] + 6.0;
        double gTop = rowYs[0] - 6.0, gBot = rowYs[^1] + 6.0;

        var above = new List<PaddleOcrResultRegion>();
        var below = new List<PaddleOcrResultRegion>();
        var inside = new List<PaddleOcrResultRegion>();

        foreach (var r in regions)
        {
            if (string.IsNullOrWhiteSpace(r.Text)) continue;
            var cx = r.Rect.Center.X;
            var cy = r.Rect.Center.Y;
            if (cy < gTop) above.Add(r);
            else if (cy > gBot) below.Add(r);
            else if (cx >= gLeft && cx <= gRight) inside.Add(r);
        }

        if (inside.Count < Math.Max(4, regions.Count * 0.50)) return false;

        int numR = rowYs.Count - 1;
        int numC = colXs.Count - 1;
        if (numR > 160 || numC > 35) return false;

        var grid = new List<PaddleOcrResultRegion>[numR, numC];
        for (int r = 0; r < numR; r++)
            for (int c = 0; c < numC; c++)
                grid[r, c] = new List<PaddleOcrResultRegion>();

        foreach (var reg in inside)
        {
            double cx = reg.Rect.Center.X;
            double cy = reg.Rect.Center.Y;
            int rIdx = -1, cIdx = -1;
            for (int r = 0; r < numR; r++)
            {
                double lo = r == 0 ? rowYs[0] - 6.0 : rowYs[r];
                double hi = r == numR - 1 ? rowYs[numR] + 6.0 : rowYs[r + 1];
                if (cy >= lo && cy <= hi) { rIdx = r; break; }
            }
            for (int c = 0; c < numC; c++)
            {
                double lo = c == 0 ? colXs[0] - 6.0 : colXs[c];
                double hi = c == numC - 1 ? colXs[numC] + 6.0 : colXs[c + 1];
                if (cx >= lo && cx <= hi) { cIdx = c; break; }
            }
            if (rIdx >= 0 && cIdx >= 0) grid[rIdx, cIdx].Add(reg);
        }

        if (above.Count > 0) rows.AddRange(BuildCoordinateGridFromRegions(above));
        for (int r = 0; r < numR; r++)
        {
            var rowCells = new List<string>(numC);
            bool any = false;
            for (int c = 0; c < numC; c++)
            {
                var items = grid[r, c]
                    .OrderBy(x => Math.Round(x.Rect.Center.Y / 8.0))
                    .ThenBy(x => x.Rect.Center.X)
                    .Select(x => x.Text.Trim())
                    .Where(t => !string.IsNullOrEmpty(t))
                    .ToList();
                var joined = string.Join(" ", items);
                if (!string.IsNullOrEmpty(joined)) any = true;
                rowCells.Add(joined);
            }
            if (any) rows.Add(rowCells);
        }
        if (below.Count > 0) rows.AddRange(BuildCoordinateGridFromRegions(below));

        PadRowsToUniformWidth(rows);
        return rows.Count >= 2;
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
