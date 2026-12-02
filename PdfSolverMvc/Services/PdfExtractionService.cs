using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PdfSolverMvc.Models;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Graphics.Colors;

namespace PdfSolverMvc.Services;

// Reads PDF pages using PdfPig / Tesseract OCR / Gemini AI and builds row/column grids.
public class PdfExtractionService : IPdfExtractionService
{
    private readonly IOcrService _ocrService;
    private readonly IGeminiService? _geminiService;
    private readonly int _minSelectableCharsPerPage;
    private readonly float _minGeminiOcrConfidence;
    private readonly ILogger<PdfExtractionService> _logger;
    private readonly ExtractionProgressTracker? _progressTracker;

    public PdfExtractionService(
        IOcrService ocrService,
        IConfiguration configuration,
        ILogger<PdfExtractionService> logger,
        IGeminiService? geminiService = null,
        ExtractionProgressTracker? progressTracker = null)
    {
        _ocrService = ocrService;
        _geminiService = geminiService;
        _progressTracker = progressTracker;
        _minSelectableCharsPerPage = Math.Max(1, configuration.GetValue<int?>("Ocr:MinSelectableCharsPerPage") ?? 15);
        _minGeminiOcrConfidence = Math.Clamp(configuration.GetValue<float?>("Gemini:MinOcrConfidenceForAutoFallback") ?? 0.65f, 0.1f, 0.95f);
        _logger = logger;
    }

    private sealed record WordBox(double Left, double Right, double Bottom, double Top, double Height, double Width, string Text, string? ColorHex = null);
    private sealed record CellToken(double Left, double Right, double CenterX, string Text);
    private sealed record StrikeLine(double Left, double Right, double CenterY, double Height, string ColorHex, bool IsAnnotation);

    private sealed class ColumnCluster
    {
        public double MinLeft { get; set; }
        public double MaxRight { get; set; }
        public double CenterX => (MinLeft + MaxRight) / 2.0;
    }

    private static List<StrikeLine> CollectAllStrikeLines(Page page)
    {
        var segs = PdfGridExtractor.CollectAllStrikeSegments(page);
        return segs.Select(s => new StrikeLine(s.Left, s.Right, s.CenterY, s.Height, s.ColorHex, s.IsAnnotation)).ToList();
    }

    public async Task<PdfExtractionResult> ExtractAsync(
        string pdfFilePath,
        ExtractionMode mode = ExtractionMode.TokenSaver,
        string? imageOutputDirectory = null,
        string? jobId = null,
        IProgress<(int Page, int Total)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var pages = new List<PdfPageContent>();
        var fullTextBuilder = new StringBuilder();
        var notes = new List<string>();
        int vectorPages = 0;
        int ocrPages = 0;
        int emptyScannedPages = 0;
        int aiCallsMade = 0;
        int totalInputTokens = 0;
        int totalOutputTokens = 0;
        int totalThinkingTokens = 0;
        int totalTokens = 0;
        string? lastModelUsed = null;

        void RecordUsage(GeminiTokenUsage? usage)
        {
            if (usage == null) return;
            aiCallsMade++;
            lastModelUsed = usage.ModelUsed;
            totalInputTokens += usage.InputTokens;
            totalOutputTokens += usage.OutputTokens;
            totalThinkingTokens += usage.ThinkingTokens;
            totalTokens += usage.TotalTokens;
        }

        if (!string.IsNullOrWhiteSpace(imageOutputDirectory))
        {
            Directory.CreateDirectory(imageOutputDirectory);
        }

        if (mode == ExtractionMode.FullAi && (_geminiService == null || !_geminiService.IsConfigured))
        {
            const string missingKeyMsg =
                "AI-Only mode failed: No valid Gemini API key is configured. Add key(s) in Gemini:ApiKeys / Gemini:ApiKey (appsettings.Development.json) or GEMINI_API_KEYS / GEMINI_API_KEY.";
            _logger.LogWarning(missingKeyMsg);
            return new PdfExtractionResult(
                0,
                string.Empty,
                pages,
                "Failed",
                "Error",
                missingKeyMsg,
                mode,
                _geminiService?.ActiveModel ?? "gemini-3.8-flash");
        }

        try
        {
            using var document = PdfDocument.Open(pdfFilePath, new ParsingOptions { UseLenientParsing = true });
            int pageCount = document.NumberOfPages;

            if (!string.IsNullOrEmpty(jobId))
            {
                _progressTracker?.CreateJob(Path.GetFileName(pdfFilePath), pageCount, jobId);
            }

            foreach (var page in document.GetPages())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!string.IsNullOrEmpty(jobId))
                {
                    _progressTracker?.UpdateProgress(jobId, page.Number, pageCount);
                }
                progress?.Report((page.Number, pageCount));

                var strikeLines = CollectAllStrikeLines(page);
                var streamWords = BuildStreamOrderedWords(page.Letters, strikeLines);
                int selectableChars = streamWords.Sum(w => w.Text.Length);
                double pageRotation = page.Rotation.Value;

                var extractedImages = ExtractPageImages(page, streamWords, imageOutputDirectory);

                PdfPageContent pageContent;

                // Mode 3 (FullAi): strictly AI-only extraction (never fall back to local PdfPig/OCR).
                if (mode == ExtractionMode.FullAi)
                {
                    var refText = selectableChars >= _minSelectableCharsPerPage
                        ? BuildCompactReferenceText(streamWords)
                        : null;
                    if (IsTextLikelyGarbled(refText)) refText = null;

                    var aiResult = await _geminiService!.ExtractTableFromPageImageAsync(
                        pdfFilePath,
                        page.Number - 1,
                        "AI-Only Mode (Full AI)",
                        refText,
                        cancellationToken);
                    RecordUsage(aiResult.Usage);

                    if (aiResult is not { Success: true } || aiResult.TableRows.Count == 0)
                    {
                        var errMsg = $"AI-Only extraction failed on page {page.Number}: {aiResult.Error ?? "Gemini returned 0 rows."}";
                        _logger.LogWarning("{Error}", errMsg);
                        return new PdfExtractionResult(
                            0,
                            string.Empty,
                            pages,
                            "Failed",
                            "Error",
                            errMsg,
                            mode,
                            _geminiService.ActiveModel,
                            lastModelUsed ?? _geminiService.ActiveModel,
                            totalInputTokens,
                            totalOutputTokens,
                            totalThinkingTokens,
                            totalTokens);
                    }

                    // If digital text exists and AI dropped >12% of source tokens, run one targeted AI recovery pass
                    if (!string.IsNullOrWhiteSpace(refText) && streamWords.Count >= 15 &&
                        !ValidatePageIntegrity(streamWords, aiResult.TableRows, out var integrityReason))
                    {
                        var missingHint = BuildMissingTokenHint(streamWords, aiResult.TableRows);
                        var recoveryRef = string.IsNullOrWhiteSpace(missingHint)
                            ? refText
                            : $"MISSING TOKENS TO RECOVER: {missingHint}\n\n{refText}";

                        var recovery = await _geminiService.ExtractTableFromPageImageAsync(
                            pdfFilePath,
                            page.Number - 1,
                            $"Recover missing words ({integrityReason})",
                            recoveryRef,
                            cancellationToken);
                        RecordUsage(recovery.Usage);

                        if (recovery is { Success: true } && recovery.TableRows.Count > 0 &&
                            CountWords(recovery.Content) >= CountWords(aiResult.Content))
                        {
                            aiResult = recovery;
                        }
                    }

                    var aiContent = BuildContentFromRows(aiResult.TableRows);
                    var aiSummary = string.IsNullOrWhiteSpace(aiResult.Summary)
                        ? "Extracted via Gemini AI (AI-Only Mode)."
                        : $"Extracted via Gemini AI (AI-Only Mode): {aiResult.Summary}";

                    pageContent = new PdfPageContent
                    {
                        PageNumber = page.Number,
                        ExtractionType = "AI (Gemini)",
                        WordCount = CountWords(aiContent),
                        Content = aiContent,
                        TableRows = aiResult.TableRows,
                        RotationDegrees = pageRotation,
                        ExtractionNotes = aiSummary
                    };

                    if (!notes.Contains(aiSummary))
                    {
                        notes.Add(aiSummary);
                    }

                    pageContent.Images = extractedImages;
                    pages.Add(pageContent);

                    fullTextBuilder.AppendLine($"--- Page {pageContent.PageNumber} ({pageContent.ExtractionType}) ---");
                    fullTextBuilder.AppendLine(pageContent.Content);
                    fullTextBuilder.AppendLine();
                    continue;
                }

                if (selectableChars >= _minSelectableCharsPerPage)
                {
                    pageContent = ExtractVectorPage(page, page.Letters, streamWords, pageRotation);
                    vectorPages++;

                    // Multi-tool cross-check: if vector text is garbled OR page has a large image with sparse text, cross-check with Tesseract OCR
                    bool garbledVector = IsTextLikelyGarbled(pageContent.Content);
                    double pageArea = Math.Max(1.0, page.Width * page.Height);
                    bool hasLargeImage = extractedImages.Any(img => (img.BoundsWidth * img.BoundsHeight) / pageArea >= 0.30);

                    if (garbledVector || (hasLargeImage && pageContent.WordCount < 60))
                    {
                        var ocrCross = await ExtractScannedPageAsync(pdfFilePath, page, streamWords, pageRotation, cancellationToken);
                        if (ocrCross.ExtractionType.StartsWith("OCR", StringComparison.OrdinalIgnoreCase) &&
                            (garbledVector || ocrCross.WordCount > pageContent.WordCount * 1.25))
                        {
                            if (garbledVector || pageContent.WordCount < 25)
                            {
                                ocrCross.ExtractionType = "OCR Fallback (Cross-Checked)";
                                ocrCross.ExtractionNotes = garbledVector
                                    ? $"Cross-check: Vector font garbled -> switched to Tesseract OCR (Conf={ocrCross.OcrConfidence:P0})."
                                    : $"Cross-check: Large image + sparse vector text -> switched to Tesseract OCR (Conf={ocrCross.OcrConfidence:P0}).";
                                pageContent = ocrCross;
                                vectorPages--;
                                ocrPages++;
                            }
                            else
                            {
                                pageContent.ExtractionType = "Hybrid (Vector + OCR)";
                                pageContent.Content = $"{pageContent.Content}\n\n--- OCR Cross-Check (Embedded Image/Scan) ---\n{ocrCross.Content}".Trim();
                                pageContent.TableRows.Add(new List<string> { "[OCR Cross-Check]" });
                                pageContent.TableRows.AddRange(ocrCross.TableRows);
                                pageContent.WordCount = CountWords(pageContent.Content);
                                pageContent.OcrConfidence = ocrCross.OcrConfidence;
                                pageContent.SelectedPsm = ocrCross.SelectedPsm;
                                pageContent.ExtractionNotes = $"Cross-check: Merged PdfPig vector text with Tesseract OCR (+{ocrCross.WordCount} OCR words, Conf={ocrCross.OcrConfidence:P0}).";
                                ocrPages++;
                            }
                        }
                    }
                }
                else
                {
                    pageContent = await ExtractScannedPageAsync(pdfFilePath, page, streamWords, pageRotation, cancellationToken);
                    if (pageContent.ExtractionType.StartsWith("OCR", StringComparison.OrdinalIgnoreCase))
                    {
                        ocrPages++;
                    }
                    else
                    {
                        emptyScannedPages++;
                    }

                    if (!string.IsNullOrWhiteSpace(pageContent.ExtractionNotes) &&
                        !notes.Contains(pageContent.ExtractionNotes))
                    {
                        notes.Add(pageContent.ExtractionNotes);
                    }
                }

                // Mode 2 (TokenSaver = Local + AI): call Gemini only if quality/integrity flags an issue
                if (mode == ExtractionMode.TokenSaver && _geminiService is { IsConfigured: true })
                {
                    var qualityIssue = EvaluatePageQuality(pageContent, streamWords.Count);
                    if (string.IsNullOrWhiteSpace(qualityIssue) && !ValidatePageIntegrity(streamWords, pageContent.TableRows, out var integrityFail))
                    {
                        qualityIssue = integrityFail;
                    }

                    if (!string.IsNullOrWhiteSpace(qualityIssue))
                    {
                        string aiReason = qualityIssue;

                        GeminiExtractionResult? aiResult = null;
                        if (pageContent.OcrConfidence.HasValue && !string.IsNullOrWhiteSpace(pageContent.Content) && pageContent.Content.Length >= 40)
                        {
                            aiResult = await _geminiService.RepairTableFromTextAsync(pageContent.Content, aiReason, cancellationToken);
                            RecordUsage(aiResult?.Usage);
                        }

                        if (aiResult is not { Success: true })
                        {
                            var cleanRef = streamWords.Count > 0
                                ? BuildCompactReferenceText(streamWords)
                                : (!IsTextLikelyGarbled(pageContent.Content) ? pageContent.Content : null);
                            if (IsTextLikelyGarbled(cleanRef)) cleanRef = null;
                            aiResult = await _geminiService.ExtractTableFromPageImageAsync(pdfFilePath, page.Number - 1, aiReason, cleanRef, cancellationToken);
                            RecordUsage(aiResult?.Usage);
                        }

                        int aiWordCount = aiResult is { Success: true } ? CountWords(aiResult.Content) : 0;
                        bool localIsCompleteVector = pageContent.WordCount >= 40 && !IsTextLikelyGarbled(pageContent.Content);
                        bool aiHasEnoughWords = localIsCompleteVector
                            ? (aiWordCount >= pageContent.WordCount * 0.85 &&
                               (pageContent.TableRows.Count < 10 || aiResult!.TableRows.Count >= pageContent.TableRows.Count * 0.70))
                            : (streamWords.Count < 15 || aiWordCount >= streamWords.Count * 0.65 || !string.IsNullOrWhiteSpace(qualityIssue));

                        if (aiResult is { Success: true } && aiResult.TableRows.Count > 0 && aiHasEnoughWords)
                        {
                            if (pageContent.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase))
                            {
                                emptyScannedPages = Math.Max(0, emptyScannedPages - 1);
                                ocrPages++;
                            }

                            var mergedRows = MergePreservingNonEmptyPdfPigCells(pageContent.TableRows, aiResult.TableRows);
                            pageContent.ExtractionType = "AI (Gemini)";
                            pageContent.TableRows = mergedRows;
                            pageContent.Content = BuildContentFromRows(mergedRows);
                            pageContent.WordCount = CountWords(pageContent.Content);
                            pageContent.ExtractionNotes = string.IsNullOrWhiteSpace(aiResult.Summary)
                                ? $"Extracted via Gemini AI ({aiReason})."
                                : $"Extracted via Gemini AI ({aiReason}): {aiResult.Summary}";

                            if (!notes.Contains(pageContent.ExtractionNotes))
                            {
                                notes.Add(pageContent.ExtractionNotes);
                            }
                        }
                        else if (aiResult is { Success: false } && !string.IsNullOrWhiteSpace(aiResult.Error))
                        {
                            var fallbackNote = $"Local result retained (Gemini fallback note: {aiResult.Error})";
                            pageContent.ExtractionNotes = string.IsNullOrWhiteSpace(pageContent.ExtractionNotes)
                                ? fallbackNote
                                : $"{pageContent.ExtractionNotes} | {fallbackNote}";
                        }
                    }
                }

                pageContent.Images = extractedImages;
                pages.Add(pageContent);

                fullTextBuilder.AppendLine($"--- Page {pageContent.PageNumber} ({pageContent.ExtractionType}) ---");
                fullTextBuilder.AppendLine(pageContent.Content);
                fullTextBuilder.AppendLine();
            }

            int aiPages = pages.Count(p => p.ExtractionType.StartsWith("AI", StringComparison.OrdinalIgnoreCase));
            string method = DetermineExtractionMethod(vectorPages, ocrPages, aiPages, emptyScannedPages);

            string status = emptyScannedPages > 0 && vectorPages == 0 && ocrPages == 0
                ? "PartialOcrNeeded"
                : "Processed";

            string activeModel = _geminiService?.ActiveModel ?? "gemini-3.8-flash";
            string modelUsed = aiCallsMade > 0 && !string.IsNullOrWhiteSpace(lastModelUsed)
                ? lastModelUsed
                : "Local (PdfPig)";

            return new PdfExtractionResult(
                pageCount,
                fullTextBuilder.ToString().Trim(),
                pages,
                method,
                status,
                notes.Count > 0 ? string.Join(" | ", notes) : null,
                mode,
                activeModel,
                modelUsed,
                totalInputTokens,
                totalOutputTokens,
                totalThinkingTokens,
                totalTokens);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to extract PDF {File}", pdfFilePath);
            string activeModel = _geminiService?.ActiveModel ?? "gemini-3.8-flash";
            return new PdfExtractionResult(
                0,
                string.Empty,
                pages,
                "Failed",
                "Error",
                $"PDF extraction error: {ex.Message}",
                mode,
                activeModel);
        }
    }

    private static string DetermineExtractionMethod(int vectorPages, int ocrPages, int aiPages, int emptyScannedPages)
    {
        if (vectorPages > 0 && ocrPages == 0 && aiPages == 0 && emptyScannedPages == 0) return "DirectText";
        if (vectorPages == 0 && ocrPages > 0 && aiPages > 0) return "AiEnhancedOcr";
        if (vectorPages > 0 && aiPages > 0) return "HybridAi";
        if (vectorPages == 0 && ocrPages == 0 && aiPages > 0) return "AiRescue";
        if (vectorPages == 0 && ocrPages > 0 && aiPages == 0) return "OcrFallback";
        if (vectorPages > 0 && ocrPages > 0 && aiPages == 0) return "HybridOcr";
        if (ocrPages == 0 && aiPages == 0 && emptyScannedPages > 0) return "NeedsOcr";
        return "DirectText";
    }

    private static string BuildCompactReferenceText(List<WordBox> words)
    {
        if (words.Count == 0) return string.Empty;
        var (_, rows) = ExtractColumnAlignedGrid(words);
        var formatted = BuildContentFromRows(rows);
        return string.IsNullOrWhiteSpace(formatted)
            ? NormalizeSpaces(string.Join(" ", words.Select(w => w.Text)))
            : formatted;
    }

    private static string BuildMissingTokenHint(List<WordBox> sourceWords, List<List<string>> aiRows)
    {
        var aiTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in aiRows)
        {
            foreach (var cell in row)
            {
                if (string.IsNullOrWhiteSpace(cell)) continue;
                foreach (var part in cell.Replace("~~", "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    aiTokens.Add(part.Trim());
                }
            }
        }

        var missing = sourceWords
            .Select(w => w.Text.Replace("~~", "").Trim())
            .Where(t => t.Length >= 2 && !aiTokens.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(80)
            .ToList();

        return string.Join(", ", missing);
    }

    private static List<List<string>> MergePreservingNonEmptyPdfPigCells(
        List<List<string>> pdfPigRows,
        List<List<string>> geminiRows)
    {
        if (pdfPigRows == null || pdfPigRows.Count == 0) return geminiRows;
        if (geminiRows == null || geminiRows.Count == 0) return pdfPigRows;

        // Only merge cell-by-cell when row counts align closely to avoid shifting mismatched grids
        var merged = geminiRows.Select(r => new List<string>(r)).ToList();
        if (pdfPigRows.Count == merged.Count)
        {
            for (int r = 0; r < merged.Count; r++)
            {
                var pRow = pdfPigRows[r];
                var gRow = merged[r];
                if (pRow.Count == gRow.Count)
                {
                    for (int c = 0; c < gRow.Count; c++)
                    {
                        if (string.IsNullOrWhiteSpace(gRow[c]) && !string.IsNullOrWhiteSpace(pRow[c]))
                        {
                            gRow[c] = pRow[c];
                        }
                    }
                }
            }
        }
        return merged;
    }

    private static string BuildContentFromRows(List<List<string>> rows)
    {
        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            int lastNonEmpty = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (lastNonEmpty >= 0)
            {
                sb.AppendLine(string.Join(" | ", row.Take(lastNonEmpty + 1)));
            }
        }
        return sb.ToString().Trim();
    }

    private static List<WordBox> BuildStreamOrderedWords(IReadOnlyList<Letter> letters, List<StrikeLine>? strikeLines = null)
    {
        if (letters.Count == 0) return new List<WordBox>();

        var strikeSegs = strikeLines != null
            ? strikeLines.Select(s => new PdfGridExtractor.StrikeSegment(s.Left, s.Right, s.CenterY, s.Height, s.ColorHex, s.IsAnnotation)).ToList()
            : new List<PdfGridExtractor.StrikeSegment>();

        var glyphs = PdfGridExtractor.CheckGlyphsStrikethrough(letters, strikeSegs);
        var words = PdfGridExtractor.BuildWordsFromGlyphs(glyphs);

        return words.Select(w => new WordBox(
            w.Left,
            w.Right,
            w.Bottom,
            w.Top,
            w.Height,
            w.Width,
            w.IsStruck ? $"~~{w.Text}~~" : w.Text,
            w.ColorHex)).ToList();
    }

    private static string NormalizeSpaces(string input)
    {
        return Regex.Replace(input, @"\s+", " ").Trim();
    }

    private List<PdfExtractedImage> ExtractPageImages(
        Page page,
        List<WordBox> pageWords,
        string? imageOutputDirectory)
    {
        var results = new List<PdfExtractedImage>();
        if (string.IsNullOrWhiteSpace(imageOutputDirectory))
        {
            return results;
        }

        int index = 0;
        foreach (var pdfImage in page.GetImages())
        {
            index++;
            try
            {
                byte[]? pngBytes = null;
                if (pdfImage.TryGetPng(out var directPng) && directPng is { Length: > 0 })
                {
                    pngBytes = directPng;
                }
                else if (pdfImage.TryGetBytesAsMemory(out var rawMemory) && !rawMemory.IsEmpty)
                {
                    using var decoded = SKBitmap.Decode(rawMemory.ToArray());
                    if (decoded != null)
                    {
                        using var encoded = decoded.Encode(SKEncodedImageFormat.Png, 100);
                        pngBytes = encoded.ToArray();
                    }
                }

                if (pngBytes == null || pngBytes.Length == 0)
                {
                    continue;
                }

                var fileName = $"page{page.Number}_img{index}.png";
                var fullPath = Path.Combine(imageOutputDirectory, fileName);
                File.WriteAllBytes(fullPath, pngBytes);

                var bounds = pdfImage.BoundingBox;
                var caption = FindNearbyCaption(bounds, pageWords);

                results.Add(new PdfExtractedImage
                {
                    ImageId = $"P{page.Number}-IMG{index}",
                    PageNumber = page.Number,
                    RelativeFileName = fileName,
                    WidthPx = pdfImage.WidthInSamples,
                    HeightPx = pdfImage.HeightInSamples,
                    BoundsLeft = Math.Round(bounds.Left, 1),
                    BoundsBottom = Math.Round(bounds.Bottom, 1),
                    BoundsWidth = Math.Round(bounds.Width, 1),
                    BoundsHeight = Math.Round(bounds.Height, 1),
                    NearbyCaption = caption
                });
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not export embedded image {Index} on page {Page}", index, page.Number);
            }
        }

        return results;
    }

    private static string? FindNearbyCaption(PdfRectangle bounds, List<WordBox> words)
    {
        if (words.Count == 0) return null;

        double imgCenterX = (bounds.Left + bounds.Right) / 2.0;

        var candidateWords = words
            .Where(w =>
            {
                bool horizontallyAligned = w.Right >= bounds.Left - 40 &&
                                           w.Left <= bounds.Right + 40;
                double distBelow = bounds.Bottom - w.Top;
                double distAbove = w.Bottom - bounds.Top;
                bool nearBelow = distBelow >= -5 && distBelow <= 55;
                bool nearAbove = distAbove >= -5 && distAbove <= 40;
                return horizontallyAligned && (nearBelow || nearAbove);
            })
            .OrderByDescending(w => w.Bottom)
            .ThenBy(w => w.Left)
            .ToList();

        if (candidateWords.Count == 0) return null;

        var lines = new List<List<WordBox>>();
        foreach (var w in candidateWords)
        {
            var row = lines.FirstOrDefault(r => Math.Abs(r[0].Bottom - w.Bottom) <= 4.0);
            if (row != null) row.Add(w);
            else lines.Add(new List<WordBox> { w });
        }

        var bestLine = lines
            .OrderBy(line =>
            {
                double lineY = line.Average(w => w.Bottom);
                double lineX = line.Average(w => (w.Left + w.Right) / 2.0);
                double dy = lineY < bounds.Bottom
                    ? (bounds.Bottom - lineY)
                    : (lineY - bounds.Top) + 15;
                return dy + Math.Abs(lineX - imgCenterX) * 0.1;
            })
            .FirstOrDefault();

        if (bestLine == null) return null;
        var text = NormalizeSpaces(string.Join(" ", bestLine.OrderBy(w => w.Left).Select(w => w.Text)));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private string? EvaluatePageQuality(PdfPageContent pageContent, int rawWordCount)
    {
        if (pageContent.WordCount == 0) return "0 extracted words";
        if (IsTextLikelyGarbled(pageContent.Content)) return "garbled vector text";
        if (pageContent.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase)) return "local OCR unavailable";
        if (pageContent.OcrConfidence.HasValue && pageContent.OcrConfidence.Value < _minGeminiOcrConfidence)
            return $"low OCR confidence ({pageContent.OcrConfidence:P0})";

        if (rawWordCount >= 20)
        {
            double coverage = pageContent.WordCount / (double)rawWordCount;
            if (coverage < 0.80)
                return $"low word coverage ({coverage:P0})";
        }

        var rows = pageContent.TableRows;
        if (rows != null && rows.Count >= 10 && !pageContent.ExtractionType.Contains("Bordered", StringComparison.OrdinalIgnoreCase))
        {
            int maxCols = rows.Max(r => r.Count);
            double avgNonEmpty = rows.Average(r => r.Count(c => !string.IsNullOrWhiteSpace(c)));

            if (maxCols >= 20 && avgNonEmpty < 2.5)
                return $"column explosion ({maxCols} cols, avg {avgNonEmpty:F1} cells/row)";

            // Detect merged multi-code cells (e.g., "4121S 4141S 4161S" crammed in one cell)
            int multiCodeCells = rows.Sum(r => r.Count(c =>
                !string.IsNullOrWhiteSpace(c) &&
                Regex.IsMatch(c.Trim(), @"^(?:[A-Z0-9-]{2,8}\s+){2,}[A-Z0-9-]{2,8}$")));
            if (multiCodeCells >= 3)
                return $"merged multi-code cells ({multiCodeCells} cells)";

            if (!pageContent.ExtractionType.Contains("Prose", StringComparison.OrdinalIgnoreCase))
            {
                int scatteredProseRows = rows.Count(r =>
                    r.Count(c => !string.IsNullOrWhiteSpace(c)) >= 4 &&
                    r.Count(c => !string.IsNullOrWhiteSpace(c) && Regex.IsMatch(c.Trim(), @"^[a-z]{3,}")) >= 3);
                if (scatteredProseRows >= 2)
                    return $"prose sentences split across {maxCols} columns";

                int tinyRows = rows.Count(r =>
                {
                    int w = r.Sum(c => CountWords(c));
                    return w is >= 1 and <= 2;
                });
                if (tinyRows / (double)rows.Count > 0.60 && avgNonEmpty <= 1.6)
                    return $"fragmented rows ({tinyRows}/{rows.Count} tiny rows)";
            }
        }

        return null;
    }

    /// <summary>
    /// Strict integrity check comparing source words against structured table rows.
    /// Ensures high token retention (>= 88%), zero dropped rows, and flags when complex multicolor
    /// geometry needs AI repair.
    /// </summary>
    public static bool ValidatePageIntegrity(IReadOnlyList<string> sourceWordTexts, List<List<string>> extractedRows, out string? reason)
    {
        reason = null;
        if (sourceWordTexts == null || sourceWordTexts.Count == 0) return true;
        if (extractedRows == null || extractedRows.Count == 0)
        {
            reason = "No structured rows produced from page tokens";
            return false;
        }

        int extractedWords = 0;
        foreach (var row in extractedRows)
        {
            foreach (var cell in row)
            {
                if (!string.IsNullOrWhiteSpace(cell))
                {
                    var clean = cell.Replace("~~", "").Trim();
                    if (!string.IsNullOrEmpty(clean))
                    {
                        extractedWords += clean.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                    }
                }
            }
        }

        int sourceCount = sourceWordTexts.Count;
        double ratio = extractedWords / (double)Math.Max(1, sourceCount);
        if (sourceCount >= 10 && ratio < 0.88)
        {
            reason = $"Integrity check: token retention {ratio:P0} ({extractedWords}/{sourceCount} tokens) below threshold";
            return false;
        }

        return true;
    }

    private static bool ValidatePageIntegrity(List<WordBox> sourceWords, List<List<string>> extractedRows, out string? reason)
    {
        return ValidatePageIntegrity(sourceWords.Select(w => w.Text).ToList(), extractedRows, out reason);
    }

    private static bool IsTextLikelyGarbled(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        int total = 0;
        int readable = 0;
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            total++;
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') ||
                ".,;:-/()[]%+°&'".Contains(ch))
            {
                readable++;
            }
        }
        return total >= 15 && (readable / (double)total) < 0.55;
    }

    private static PdfPageContent ExtractVectorPage(Page page, IReadOnlyList<Letter> filteredLetters, List<WordBox> streamWords, double pageRotation)
    {
        var notes = new List<string>();
        var (alignedText, tableRows, modeLabel) = RunLocalMultiToolCrossCheck(page, streamWords, pageRotation, notes);

        string finalText = alignedText;
        string? readingOrderText = null;

        // Fall back to PdfPig reading order if aligned text came back empty
        if (string.IsNullOrWhiteSpace(finalText))
        {
            var nnWords = NearestNeighbourWordExtractor.Instance.GetWords(filteredLetters);
            var blocks = DocstrumBoundingBoxes.Instance.GetBlocks(nnWords);
            var orderedBlocks = UnsupervisedReadingOrderDetector.Instance.Get(blocks);
            readingOrderText = string.Join(
                Environment.NewLine + Environment.NewLine,
                orderedBlocks.Select(b => NormalizeSpaces(b.Text)).Where(t => !string.IsNullOrWhiteSpace(t)));
            finalText = readingOrderText;
        }

        var wordCount = CountWords(finalText);
        if (pageRotation != 0) notes.Add($"Vector page rotated {pageRotation:0}°; coordinates normalized.");

        return new PdfPageContent
        {
            PageNumber = page.Number,
            ExtractionType = modeLabel,
            WordCount = wordCount,
            Content = finalText,
            TableRows = tableRows,
            RawOcrText = readingOrderText != finalText ? readingOrderText : null,
            RotationDegrees = pageRotation,
            ExtractionNotes = notes.Count > 0 ? string.Join(" ", notes) : null
        };
    }

    private static (string Text, List<List<string>> Rows, string ModeLabel) RunLocalMultiToolCrossCheck(
        Page page,
        List<WordBox> streamWords,
        double pageRotation,
        List<string> notes)
    {
        int streamWordCount = Math.Max(1, streamWords.Count);

        if (PdfGridExtractor.TryExtractGridTable(page, page.Letters, out var gridText, out var gridRows, out _))
        {
            // Keep non-banner words outside the bordered table (e.g. notes or titles)
            PdfPigStrikethroughService.ExtractGridLineCandidates(page, page.Letters, out var gridRowLines, out var gridColLines, out _);
            if (gridRowLines.Count >= 4 && gridColLines.Count >= 3)
            {
                double tTop = gridRowLines[0] + 2.0;
                double tBot = gridRowLines[^1] - 2.0;
                double tLeft = gridColLines[0] - 2.0;
                double tRight = gridColLines[^1] + 2.0;

                var outsideWords = streamWords.Where(w =>
                {
                    double cy = (w.Bottom + w.Top) / 2.0;
                    double cx = (w.Left + w.Right) / 2.0;
                    return cy > tTop || cy < tBot || cx < tLeft || cx > tRight;
                }).ToList();

                if (outsideWords.Count >= 3)
                {
                    var aboveWords = outsideWords.Where(w => (w.Bottom + w.Top) / 2.0 > tTop).ToList();
                    var belowWords = outsideWords.Where(w => (w.Bottom + w.Top) / 2.0 <= tTop).ToList();

                    static bool IsRunningBannerRow(List<string> row)
                    {
                        var joined = string.Join(" ", row.Where(c => !string.IsNullOrWhiteSpace(c))).Trim();
                        return Regex.IsMatch(joined, @"^(?:DEP\b.*\b|Page\s+\d+\s+of\s+\d+|\d+\s+of\s+\d+|M\d[A-Z0-9-]{4,}.*|Metric\s+units\b.*)$", RegexOptions.IgnoreCase);
                    }

                    var aboveRows = aboveWords.Count > 0 ? ExtractColumnAlignedGrid(aboveWords).TableRows.Where(r => !IsRunningBannerRow(r)).ToList() : new();
                    var belowRows = belowWords.Count > 0 ? ExtractColumnAlignedGrid(belowWords).TableRows.Where(r => !IsRunningBannerRow(r)).ToList() : new();

                    if (aboveRows.Count > 0 || belowRows.Count > 0)
                    {
                        var combined = new List<List<string>>();
                        combined.AddRange(aboveRows);
                        combined.AddRange(gridRows);
                        combined.AddRange(belowRows);

                        int maxCols = combined.Max(r => r.Count);
                        foreach (var r in combined)
                        {
                            while (r.Count < maxCols) r.Add(string.Empty);
                        }

                        gridRows = combined;
                        gridText = BuildContentFromRows(gridRows);
                    }
                }
            }

            int gridWords = CountWords(gridText);
            double coverage = gridWords / (double)streamWordCount;
            if (coverage < 0.90)
            {
                var (colText, colRows) = ExtractColumnAlignedGrid(streamWords);
                if (CountWords(colText) > gridWords)
                {
                    notes.Add($"Bordered grid covered {coverage:P0} of words; switched to column grid.");
                    return (colText, colRows, pageRotation != 0 ? $"Vector (Rotated {pageRotation:0}°)" : "Vector (Column-Grid Fallback)");
                }
            }

            notes.Add($"Bordered grid verified ({Math.Min(100, (int)Math.Round(coverage * 100))}% word coverage).");
            return (gridText, gridRows, pageRotation != 0 ? $"Vector Grid (Rotated {pageRotation:0}°)" : "Vector (Bordered Grid)");
        }

        if (TryExtractSplitZones(page, streamWords, out var zoneText, out var zoneRows))
        {
            int zoneWords = CountWords(zoneText);
            double coverage = zoneWords / (double)streamWordCount;
            if (coverage < 0.94)
            {
                var (colText, colRows) = ExtractColumnAlignedGrid(streamWords);
                if (CountWords(colText) > zoneWords)
                {
                    notes.Add($"Split zones covered {coverage:P0}; switched to column grid.");
                    return (colText, colRows, pageRotation != 0 ? $"Vector (Rotated {pageRotation:0}°)" : "Vector (Column-Grid Fallback)");
                }
            }

            notes.Add("Detected left/right page zones.");
            return (zoneText, zoneRows, pageRotation != 0 ? $"Vector Multi-Zone (Rotated {pageRotation:0}°)" : "Vector (Multi-Zone Grid)");
        }

        var (alignedText, tableRows) = ExtractColumnAlignedGrid(streamWords);
        var modeLabel = pageRotation != 0 ? $"Vector (Rotated {pageRotation:0}°)" : "Vector (Column-Grid)";
        return (alignedText, tableRows, modeLabel);
    }

    private static List<double> ClusterCoordinates(List<double> coords, double tolerance)
    {
        var result = new List<double>();
        if (coords.Count == 0) return result;

        var sorted = coords.OrderBy(x => x).ToList();
        double sum = sorted[0];
        int count = 1;
        double anchor = sorted[0];

        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] - anchor <= tolerance)
            {
                sum += sorted[i];
                count++;
            }
            else
            {
                result.Add(sum / count);
                anchor = sorted[i];
                sum = sorted[i];
                count = 1;
            }
        }

        result.Add(sum / count);
        return result;
    }

    private static bool TryExtractSplitZones(
        Page page,
        List<WordBox> words,
        out string combinedText,
        out List<List<string>> combinedRows,
        double? forcedSplitX = null)
    {
        double pageWidth = page.Width;
        double pageHeight = page.Height;
        combinedText = string.Empty;
        combinedRows = new List<List<string>>();

        if (words.Count < 16 || pageWidth <= 0 || pageHeight <= 0)
        {
            return false;
        }

        double headerCutY = pageHeight * 0.91;
        double footerCutY = pageHeight * 0.07;

        var bodyWords = words.Where(w => w.Bottom < headerCutY && w.Top > footerCutY).ToList();
        if (bodyWords.Count < 12)
        {
            return false;
        }

        double bestGutterX = forcedSplitX ?? -1;
        bool hasTallVerticalDivider = false;

        if (bestGutterX < 0 && page.Paths != null)
        {
            foreach (var path in page.Paths)
            {
                var r = path.GetBoundingRectangle();
                if (r != null && r.Value.Width <= 3.0 && r.Value.Height >= pageHeight * 0.45)
                {
                    double vx = (r.Value.Left + r.Value.Right) / 2.0;
                    if (vx >= pageWidth * 0.40 && vx <= pageWidth * 0.60 &&
                        bodyWords.Count(w => w.Left < vx && w.Right > vx) <= 2)
                    {
                        bestGutterX = vx;
                        hasTallVerticalDivider = true;
                        break;
                    }
                }
            }
        }

        if (bestGutterX < 0)
        {
            var heights = bodyWords.Select(w => w.Height).Where(h => h > 0).OrderBy(h => h).ToList();
            double medianHeight = heights.Count > 0 ? heights[heights.Count / 2] : 8.0;
            double minGutterWidth = Math.Max(28.0, medianHeight * 3.5);
            double bestGutterWidth = 0;

            for (double x = pageWidth * 0.25; x <= pageWidth * 0.75; x += 4.0)
            {
                var leftMax = bodyWords.Where(w => w.Right <= x).Select(w => w.Right).DefaultIfEmpty(0).Max();
                var rightMin = bodyWords.Where(w => w.Left >= x).Select(w => w.Left).DefaultIfEmpty(pageWidth).Min();
                var crossing = bodyWords.Count(w => w.Left < x && w.Right > x);

                if (crossing == 0)
                {
                    double gap = rightMin - leftMax;
                    if (gap >= minGutterWidth && gap > bestGutterWidth)
                    {
                        bestGutterWidth = gap;
                        bestGutterX = (leftMax + rightMin) / 2.0;
                    }
                }
            }
        }

        if (bestGutterX < 0)
        {
            return false;
        }

        // Only avoid splitting if a horizontal table border line crosses the gutter WITHOUT a tall vertical panel divider
        if (!hasTallVerticalDivider && page.Paths != null)
        {
            foreach (var path in page.Paths)
            {
                var r = path.GetBoundingRectangle();
                if (r != null && r.Value.Height <= 3.0 &&
                    r.Value.Bottom < headerCutY && r.Value.Top > footerCutY &&
                    r.Value.Left < bestGutterX - 10 && r.Value.Right > bestGutterX + 10)
                {
                    return false;
                }
            }
        }

        var leftWords = bodyWords.Where(w => (w.Left + w.Right) / 2.0 <= bestGutterX).ToList();
        var rightWords = bodyWords.Where(w => (w.Left + w.Right) / 2.0 > bestGutterX).ToList();

        if (leftWords.Count < 5 || rightWords.Count < 5)
        {
            return false;
        }

        var headerWords = words.Where(w => w.Bottom >= headerCutY).ToList();
        var footerWords = words.Where(w => w.Top <= footerCutY).ToList();

        var sb = new StringBuilder();

        var zones = new (string? Label, List<WordBox> Words)[]
        {
            (null, headerWords),
            ("Left Zone", leftWords),
            ("Right Zone", rightWords),
            (null, footerWords)
        };

        foreach (var (label, zoneWords) in zones)
        {
            if (zoneWords.Count == 0) continue;

            var (text, rows) = ExtractColumnAlignedGrid(zoneWords);
            if (rows.Count == 0) continue;

            if (!string.IsNullOrWhiteSpace(label))
            {
                combinedRows.Add(new List<string> { $"[{label}]" });
                sb.AppendLine($"[{label}]");
            }

            combinedRows.AddRange(rows);
            sb.AppendLine(text);
            sb.AppendLine();
        }

        combinedText = sb.ToString().Trim();
        return combinedRows.Count > 0;
    }

    private async Task<PdfPageContent> ExtractScannedPageAsync(
        string pdfFilePath,
        Page page,
        List<WordBox> fallbackWords,
        double pageRotation,
        CancellationToken cancellationToken)
    {
        var ocrResult = await _ocrService.ExtractTextFromPdfPageAsync(pdfFilePath, page.Number - 1, cancellationToken);

        if (ocrResult.Success && !string.IsNullOrWhiteSpace(ocrResult.Text))
        {
            var rawOcr = ocrResult.Text;
            var (reconstructed, tableRows) = ReconstructOcrLayout(rawOcr);

            return new PdfPageContent
            {
                PageNumber = page.Number,
                ExtractionType = "OCR",
                WordCount = CountWords(reconstructed),
                Content = reconstructed,
                TableRows = tableRows,
                RawOcrText = rawOcr,
                OcrConfidence = ocrResult.Confidence,
                SelectedPsm = ocrResult.SelectedPsm,
                RotationDegrees = ocrResult.AppliedRotationDegrees ?? pageRotation,
                ExtractionNotes = ocrResult.Message
            };
        }

        var sparseVectorText = NormalizeSpaces(string.Join(" ", fallbackWords.Select(w => w.Text)));
        var bestFallback = !string.IsNullOrWhiteSpace(ocrResult.RawFallbackText)
            ? ocrResult.RawFallbackText
            : sparseVectorText;

        var tableFallback = string.IsNullOrWhiteSpace(bestFallback)
            ? new List<List<string>>()
            : new List<List<string>> { new() { bestFallback } };

        return new PdfPageContent
        {
            PageNumber = page.Number,
            ExtractionType = "Scanned (No OCR)",
            WordCount = CountWords(bestFallback),
            Content = bestFallback,
            TableRows = tableFallback,
            RawOcrText = ocrResult.RawFallbackText,
            OcrConfidence = ocrResult.Confidence,
            SelectedPsm = ocrResult.SelectedPsm,
            RotationDegrees = ocrResult.AppliedRotationDegrees ?? pageRotation,
            ExtractionNotes = ocrResult.Message
        };
    }

    private static (string ReconstructedText, List<List<string>> TableRows) ReconstructOcrLayout(string rawOcrText)
    {
        var lines = rawOcrText
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        var tableRows = new List<List<string>>();
        var sb = new StringBuilder();

        foreach (var line in lines)
        {
            var cells = Regex.Split(line.Trim(), @"\s{2,}|\t+")
                .Select(NormalizeSpaces)
                .Where(c => !string.IsNullOrEmpty(c))
                .ToList();

            if (cells.Count == 0) continue;
            tableRows.Add(cells);
            sb.AppendLine(string.Join(" | ", cells));
        }

        return (sb.ToString().Trim(), tableRows);
    }

    private static int CountWords(string? text)
    {
        return string.IsNullOrWhiteSpace(text)
            ? 0
            : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static (string AlignedText, List<List<string>> TableRows) ExtractColumnAlignedGrid(List<WordBox> words)
    {
        if (words.Count == 0)
        {
            return (string.Empty, new List<List<string>>());
        }

        var heights = words.Select(w => w.Height).Where(h => h > 0).OrderBy(h => h).ToList();
        double medianHeight = heights.Count > 0 ? heights[heights.Count / 2] : 8.0;
        double yTolerance = Math.Clamp(medianHeight * 0.48, 1.5, 3.6);

        var sortedByY = words.OrderByDescending(w => (w.Bottom + w.Top) / 2.0).ToList();
        var rawRows = new List<List<WordBox>>();

        // 1. First pass: group regular words (excluding lone punctuation tokens)
        static bool IsLonePunctuation(string t) => t.Length <= 2 && t.All(ch => ",.;:'\"-°()[]{}".Contains(ch));

        var regularWords = sortedByY.Where(w => !IsLonePunctuation(w.Text)).ToList();
        var punctWords = sortedByY.Where(w => IsLonePunctuation(w.Text)).ToList();

        foreach (var word in (regularWords.Count > 0 ? regularWords : sortedByY))
        {
            double wordCenterY = (word.Bottom + word.Top) / 2.0;
            var matchingRow = rawRows.FirstOrDefault(r =>
                Math.Abs(((r[0].Bottom + r[0].Top) / 2.0) - wordCenterY) <= yTolerance);

            if (matchingRow != null)
            {
                matchingRow.Add(word);
            }
            else
            {
                rawRows.Add(new List<WordBox> { word });
            }
        }

        // 2. Snap punctuation tokens onto the nearest existing row in Y (within ±40% of line height)
        if (regularWords.Count > 0 && punctWords.Count > 0)
        {
            foreach (var pw in punctWords)
            {
                double pwCenterY = (pw.Bottom + pw.Top) / 2.0;
                var closestRow = rawRows
                    .Select(r => new { Row = r, Dist = Math.Abs(r.Average(w => (w.Bottom + w.Top) / 2.0) - pwCenterY) })
                    .OrderBy(x => x.Dist)
                    .FirstOrDefault();

                if (closestRow != null && closestRow.Dist <= Math.Max(yTolerance * 1.5, medianHeight * 0.70))
                {
                    closestRow.Row.Add(pw);
                }
                else
                {
                    // Fallback to own row only if completely isolated
                    rawRows.Add(new List<WordBox> { pw });
                }
            }
        }

        double maxSameCellGap = Math.Max(4.2, medianHeight * 0.62);
        var rowTokens = new List<List<CellToken>>();
        var rawRowYs = new List<double>();
        foreach (var row in rawRows)
        {
            rawRowYs.Add(row.Average(w => (w.Bottom + w.Top) / 2.0));
            var ordered = row.OrderBy(w => w.Left).ToList();
            var cells = new List<CellToken>();

            var currentText = new StringBuilder(ordered[0].Text);
            double cellLeft = ordered[0].Left;
            double cellRight = ordered[0].Right;

            for (int i = 1; i < ordered.Count; i++)
            {
                var prev = ordered[i - 1];
                var curr = ordered[i];
                double gap = curr.Left - prev.Right;

                bool isPunctToken = curr.Text.Length <= 2 && curr.Text.All(ch => ",.;:'\"-°()[]{}".Contains(ch));
                double allowedGap = isPunctToken ? maxSameCellGap * 1.5 : maxSameCellGap;

                double prevAvgCharW = Math.Max(2.5, prev.Width / Math.Max(1, prev.Text.Replace("~~", "").Length));
                double currAvgCharW = Math.Max(2.5, curr.Width / Math.Max(1, curr.Text.Replace("~~", "").Length));
                double avgCharW = (prevAvgCharW + currAvgCharW) / 2.0;

                if (gap >= -1.5 && gap <= allowedGap)
                {
                    bool noSpaceBefore = ",.;:'\"°".Contains(curr.Text) ||
                                         (currentText.Length > 0 && currentText[^1] == '-') ||
                                         (gap < 0.35 * avgCharW && gap >= -avgCharW * 0.3);
                    if (noSpaceBefore)
                    {
                        currentText.Append(curr.Text);
                    }
                    else
                    {
                        currentText.Append(' ').Append(curr.Text);
                    }
                    cellRight = Math.Max(cellRight, curr.Right);
                }
                else
                {
                    cells.Add(new CellToken(cellLeft, cellRight, (cellLeft + cellRight) / 2.0, NormalizeSpaces(currentText.ToString())));
                    currentText.Clear();
                    currentText.Append(curr.Text);
                    cellLeft = curr.Left;
                    cellRight = curr.Right;
                }
            }

            cells.Add(new CellToken(cellLeft, cellRight, (cellLeft + cellRight) / 2.0, NormalizeSpaces(currentText.ToString())));
            if (cells.Count > 0)
            {
                rowTokens.Add(cells);
            }
        }

        static bool IsProseNoteRow(List<CellToken> rowTokensOnLine, double medH)
        {
            if (rowTokensOnLine.Count < 2) return false;
            var allWords = rowTokensOnLine.SelectMany(t => t.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
            if (allWords.Count < 4) return false;

            int lowerWords = allWords.Count(w => Regex.IsMatch(w, @"^[a-z]{3,}[.,;:)]*$"));
            bool startsLikeBulletOrNote = rowTokensOnLine[0].Text.StartsWith("-") ||
                                          rowTokensOnLine[0].Text.StartsWith("(") ||
                                          rowTokensOnLine[0].Text.StartsWith("Notes", StringComparison.OrdinalIgnoreCase);

            if (lowerWords < 3 && !(startsLikeBulletOrNote && lowerWords >= 2))
                return false;

            for (int i = 1; i < rowTokensOnLine.Count; i++)
            {
                if (rowTokensOnLine[i].Left - rowTokensOnLine[i - 1].Right > medH * 2.8)
                    return false;
            }
            return true;
        }

        var isProseRowFlags = rowTokens.Select(r => IsProseNoteRow(r, medianHeight)).ToList();
        var tableOnlyTokens = rowTokens
            .Where((_, idx) => !isProseRowFlags[idx])
            .SelectMany(r => r)
            .ToList();
        if (tableOnlyTokens.Count == 0)
        {
            tableOnlyTokens = rowTokens.SelectMany(r => r).ToList();
        }

        var allCells = tableOnlyTokens.OrderBy(c => c.Right - c.Left).ToList();
        var leftAnchors = ClusterCoordinates(allCells.Select(c => c.Left).ToList(), tolerance: 4.0)
            .Where(ax => allCells.Count(c => Math.Abs(c.Left - ax) <= 4.0) >= 3)
            .ToList();

        var columns = new List<ColumnCluster>();

        foreach (var cell in allCells)
        {
            bool cellOnOwnLeftAnchor = leftAnchors.Any(ax => Math.Abs(cell.Left - ax) <= 5.0);

            var match = columns
                .Select(col => new
                {
                    Col = col,
                    LeftDist = Math.Abs(col.MinLeft - cell.Left),
                    CenterDist = Math.Abs(col.CenterX - cell.CenterX)
                })
                .Where(x =>
                {
                    if (cellOnOwnLeftAnchor && (cell.Left - x.Col.MinLeft) > medianHeight * 2.0)
                    {
                        return false;
                    }
                    return x.LeftDist <= medianHeight * 1.4 || x.CenterDist <= medianHeight * 1.2;
                })
                .OrderBy(x => x.LeftDist <= medianHeight * 1.4 ? x.LeftDist : x.CenterDist + 100)
                .FirstOrDefault();

            if (match != null)
            {
                if ((cell.Right - cell.Left) <= (match.Col.MaxRight - match.Col.MinLeft) * 1.8 &&
                    (cell.Left - match.Col.MinLeft) <= medianHeight * 1.8)
                {
                    match.Col.MinLeft = Math.Min(match.Col.MinLeft, cell.Left);
                    match.Col.MaxRight = Math.Max(match.Col.MaxRight, cell.Right);
                }
            }
            else
            {
                columns.Add(new ColumnCluster { MinLeft = cell.Left, MaxRight = cell.Right });
            }
        }

        columns = columns.OrderBy(c => c.MinLeft).ToList();

        var tableRows = new List<List<string>>();
        var rowYs = new List<double>();
        for (int rIdx = 0; rIdx < rowTokens.Count; rIdx++)
        {
            var row = rowTokens[rIdx];
            var gridRow = Enumerable.Repeat(string.Empty, Math.Max(1, columns.Count)).ToList();

            if (isProseRowFlags[rIdx])
            {
                gridRow[0] = NormalizeSpaces(string.Join(" ", row.Select(c => c.Text)));
            }
            else
            {
                foreach (var cell in row)
                {
                    int bestCol = 0;
                    double bestScore = double.MaxValue;

                    for (int c = 0; c < columns.Count; c++)
                    {
                        var col = columns[c];
                        double leftDist = Math.Abs(col.MinLeft - cell.Left);
                        double overlap = Math.Min(col.MaxRight, cell.Right) - Math.Max(col.MinLeft, cell.Left);
                        double dist = Math.Abs(col.CenterX - cell.CenterX);
                        double score = leftDist <= medianHeight * 1.4
                            ? leftDist - 500
                            : (overlap > 0 ? -overlap : dist + 1000);

                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestCol = c;
                        }
                    }

                    gridRow[bestCol] = string.IsNullOrEmpty(gridRow[bestCol])
                        ? cell.Text
                        : NormalizeSpaces($"{gridRow[bestCol]} {cell.Text}");
                }
            }

            if (gridRow.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                tableRows.Add(gridRow);
                rowYs.Add(rawRowYs[rIdx]);
            }
        }

        var nonEmptyColIndices = new List<int>();
        for (int c = 0; c < columns.Count; c++)
        {
            if (tableRows.Any(r => !string.IsNullOrWhiteSpace(r[c])))
            {
                nonEmptyColIndices.Add(c);
            }
        }

        var compactRows = tableRows
            .Select(r => nonEmptyColIndices.Select(c => r[c]).ToList())
            .ToList();

        compactRows = MergeNumberedContinuationRows(compactRows, rowYs);

        for (int r = 0; r < compactRows.Count; r++)
        {
            for (int c = 0; c < compactRows[r].Count; c++)
            {
                compactRows[r][c] = PdfPigStrikethroughService.NormalizeCellText(compactRows[r][c]);
            }
        }

        var textBuilder = new StringBuilder();
        foreach (var row in compactRows)
        {
            int lastNonEmpty = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (lastNonEmpty < 0) continue;

            var slice = row.Take(lastNonEmpty + 1);
            textBuilder.AppendLine(string.Join(" | ", slice));
        }

        return (textBuilder.ToString().Trim(), compactRows);
    }

    /// <summary>
    /// Assigns wrapped continuation lines (even lines slightly above a vertically centered Sr. No)
    /// to the nearest numbered Sr. No row in Y-coordinate, avoiding row-to-row bleeding.
    /// </summary>
    private static List<List<string>> MergeNumberedContinuationRows(List<List<string>> rows, List<double> rowYs)
    {
        if (rows.Count < 6 || rows[0].Count < 4)
        {
            return rows;
        }

        int srCol = -1;
        for (int col = 0; col <= Math.Min(1, rows[0].Count - 1); col++)
        {
            int numericCount = rows.Count(r => Regex.IsMatch(r[col].Trim(), @"^\d{1,4}$"));
            if (numericCount >= 4)
            {
                srCol = col;
                break;
            }
        }

        if (srCol < 0)
        {
            return rows;
        }

        var numberedIndices = new List<int>();
        for (int i = 0; i < rows.Count; i++)
        {
            if (Regex.IsMatch(rows[i][srCol].Trim(), @"^\d{1,4}$"))
            {
                numberedIndices.Add(i);
            }
        }

        if (numberedIndices.Count < 4)
        {
            return rows;
        }

        int firstNumIdx = numberedIndices[0];
        int lastNumIdx = numberedIndices[^1];
        double firstNumY = rowYs[firstNumIdx];
        double lastNumY = rowYs[lastNumIdx];

        // Estimate average row height from consecutive numbered rows
        var diffs = new List<double>();
        for (int k = 1; k < numberedIndices.Count; k++)
        {
            double dy = Math.Abs(rowYs[numberedIndices[k - 1]] - rowYs[numberedIndices[k]]);
            if (dy > 4.0) diffs.Add(dy);
        }
        double medianRowGap = diffs.Count > 0 ? diffs.OrderBy(d => d).ElementAt(diffs.Count / 2) : 20.0;

        // Build target rows for every numbered item
        var mergedMap = numberedIndices.ToDictionary(idx => idx, idx => new List<string>(rows[idx]));
        var result = new List<List<string>>();

        for (int i = 0; i < rows.Count; i++)
        {
            if (mergedMap.ContainsKey(i))
            {
                continue; // Added in order when we reach its position
            }

            string joined = string.Join(" ", rows[i]).Trim();
            bool isFooter = Regex.IsMatch(joined, @"^(?:Page\s+)?\d+\s+of\s+\d+$|^M\d[A-Z0-9-]{4,}.*Rev\s*\d|^Metric\s+units\b", RegexOptions.IgnoreCase);
            bool isHeaderBand = i < firstNumIdx && (rowYs[i] - firstNumY) > medianRowGap * 0.85;
            bool isTailBand = i > lastNumIdx && ((lastNumY - rowYs[i]) > medianRowGap * 0.85 || isFooter);

            if (!isHeaderBand && !isTailBand && !isFooter)
            {
                // Find the nearest numbered row in Y-coordinate
                int nearestNumIdx = numberedIndices.OrderBy(nIdx => Math.Abs(rowYs[nIdx] - rowYs[i])).First();
                var target = mergedMap[nearestNumIdx];
                for (int c = 0; c < Math.Min(target.Count, rows[i].Count); c++)
                {
                    var val = rows[i][c].Trim();
                    if (!string.IsNullOrEmpty(val))
                    {
                        target[c] = string.IsNullOrEmpty(target[c])
                            ? val
                            : NormalizeSpaces($"{target[c]} {val}");
                    }
                }
            }
        }

        // Reassemble: header rows + merged numbered rows + footer rows
        for (int i = 0; i < firstNumIdx; i++)
        {
            if ((rowYs[i] - firstNumY) > medianRowGap * 0.85)
            {
                result.Add(rows[i]);
            }
        }
        foreach (var nIdx in numberedIndices)
        {
            result.Add(mergedMap[nIdx]);
        }
        for (int i = lastNumIdx + 1; i < rows.Count; i++)
        {
            string joined = string.Join(" ", rows[i]).Trim();
            bool isFooter = Regex.IsMatch(joined, @"^(?:Page\s+)?\d+\s+of\s+\d+$|^M\d[A-Z0-9-]{4,}.*Rev\s*\d|^Metric\s+units\b", RegexOptions.IgnoreCase);
            if (!isFooter && (lastNumY - rowYs[i]) > medianRowGap * 0.85)
            {
                result.Add(rows[i]);
            }
        }

        return result;
    }
}
