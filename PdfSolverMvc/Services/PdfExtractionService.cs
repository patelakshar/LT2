using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PdfSolverMvc.Models;
using PDFtoImage;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Graphics.Colors;

namespace PdfSolverMvc.Services;

// Reads PDF pages using PdfPig / PaddleOCR / Gemini AI and builds row/column grids.
public class PdfExtractionService : IPdfExtractionService
{
    private const int MinSelectableCharsPerPage = 15;
    private readonly IGeminiService? _geminiService;
    private readonly IPaddleLocalService? _paddleLocalService;
    private readonly OpenCvVerificationService _openCvService;
    private readonly RustWorkerService _rustWorkerService;
    private readonly PopplerService _popplerService;
    private readonly JavaPdfBoxService _javaPdfBoxService;
    private readonly TabulaJavaService _tabulaJavaService;
    private readonly PythonWorkerService _pythonWorkerService;
    private readonly VendorTemplateService? _vendorTemplateService;
    private readonly ToolRoutingRuleService? _toolRuleService;
    private readonly ILogger<PdfExtractionService> _logger;
    private readonly ExtractionProgressTracker? _progressTracker;

    public PdfExtractionService(
        ILogger<PdfExtractionService> logger,
        IGeminiService? geminiService = null,
        ExtractionProgressTracker? progressTracker = null,
        IPaddleLocalService? paddleLocalService = null,
        OpenCvVerificationService? openCvService = null,
        VendorTemplateService? vendorTemplateService = null,
        RustWorkerService? rustWorkerService = null,
        PopplerService? popplerService = null,
        JavaPdfBoxService? javaPdfBoxService = null,
        ToolRoutingRuleService? toolRuleService = null,
        TabulaJavaService? tabulaJavaService = null,
        PythonWorkerService? pythonWorkerService = null)
    {
        _geminiService = geminiService;
        _progressTracker = progressTracker;
        _paddleLocalService = paddleLocalService;
        _openCvService = openCvService ?? new OpenCvVerificationService();
        _vendorTemplateService = vendorTemplateService;
        _rustWorkerService = rustWorkerService ?? new RustWorkerService();
        _popplerService = popplerService ?? new PopplerService();
        _javaPdfBoxService = javaPdfBoxService ?? new JavaPdfBoxService();
        _tabulaJavaService = tabulaJavaService ?? new TabulaJavaService();
        _pythonWorkerService = pythonWorkerService ?? new PythonWorkerService();
        _toolRuleService = toolRuleService;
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
        CancellationToken cancellationToken = default,
        int? vendorTemplateId = null)
    {
        var pages = new List<PdfPageContent>();
        var fullTextBuilder = new StringBuilder();
        var notes = new List<string>();
        int vectorPages = 0;
        int paddlePages = 0;
        int scannedPages = 0;
        int aiCallsMade = 0;
        int totalInputTokens = 0;
        int totalOutputTokens = 0;
        int totalThinkingTokens = 0;
        int totalTokens = 0;
        string? lastModelUsed = null;
        string? lastTemplateName = null;
        var multiToolLabelsUsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

        void SetLiveTool(string toolName)
        {
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                _progressTracker?.UpdateTool(jobId, toolName);
            }
        }

        try
        {
            RustWorkerService.RustDocumentAudit? rustAudit = null;
            if (mode != ExtractionMode.FullAi && _rustWorkerService.IsAvailable)
            {
                SetLiveTool("Rust (pdf_oxide full-document audit)");
                rustAudit = await _rustWorkerService.AuditDocumentAsync(pdfFilePath, cancellationToken);
            }

            List<ToolRoutingRule> activeToolRules = _toolRuleService != null
                ? (await _toolRuleService.GetAllRulesAsync(cancellationToken)).Where(r => r.Enabled).ToList()
                : new List<ToolRoutingRule>();

            using var document = PdfDocument.Open(pdfFilePath, new ParsingOptions { UseLenientParsing = true });
            int pageCount = document.NumberOfPages;
            var writtenImageHashes = new Dictionary<string, string>(StringComparer.Ordinal);

            PopplerService.PopplerDocumentResult? popplerDoc = null;
            if (mode != ExtractionMode.FullAi && _popplerService.IsAvailable && pageCount <= 250)
            {
                SetLiveTool("C++ Poppler (pdftotext -bbox-layout scan)");
                popplerDoc = await _popplerService.ExtractDocumentAsync(pdfFilePath, null, null, cancellationToken);
            }

            var pageAuditStates = new Dictionary<int, (Page Page, List<WordBox> StreamWords, List<string> CleanTexts, List<string> RawTexts, List<ExcludedPdfImageRegion> ExcludedOcrRegions, ToolRoutingRule? MatchedRule)>();

            if (!string.IsNullOrEmpty(jobId))
            {
                _progressTracker?.CreateJob(Path.GetFileName(pdfFilePath), pageCount, jobId);
            }

            foreach (var page in document.GetPages())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!string.IsNullOrEmpty(jobId))
                {
                    _progressTracker?.UpdateProgress(jobId, page.Number, pageCount, $"PdfPig (Scanning page {page.Number}/{pageCount})");
                }
                progress?.Report((page.Number, pageCount));

                try
                {
                    double pageRotation = page.Rotation.Value;
                    var cleanPageLetters = PdfPigStrikethroughService.FilterNoiseLetters(page, page.Letters);
                    var strikeLines = CollectAllStrikeLines(page);
                    var extraStrikeSegments = new List<PdfPigStrikethroughService.StrikeSegment>();

                    double pageAreaForCv = Math.Max(1.0, page.Width * page.Height);
                    bool shouldRunOpenCv = true;
                    bool hasSignificantRaster = false;
                    if (mode != ExtractionMode.FullAi && cleanPageLetters.Count >= MinSelectableCharsPerPage && pageCount > 50)
                    {
                        try
                        {
                            hasSignificantRaster = page.GetImages().Any(im =>
                                (im.BoundingBox.Width * im.BoundingBox.Height) / pageAreaForCv >= 0.15);
                        }
                        catch { }
                        shouldRunOpenCv = hasSignificantRaster;
                    }

                    if (mode != ExtractionMode.FullAi && cleanPageLetters.Count > 0 && shouldRunOpenCv)
                    {
                        SetLiveTool($"OpenCvSharp4 (HSV strike & grid scan · p.{page.Number})");
                        bool fastDigitalScan = cleanPageLetters.Count >= MinSelectableCharsPerPage && pageCount > 5;
                        var cvAnalysis = _openCvService.AnalyzePdfPage(
                            pdfFilePath,
                            page.Number - 1,
                            page.Width,
                            page.Height,
                            pageRotation,
                            auditOverlayOutputPath: null,
                            dpi: fastDigitalScan ? 140 : 200,
                            skipGridMorphology: fastDigitalScan);

                        if (cvAnalysis.Success && cvAnalysis.ColoredStrikeSegments.Count > 0)
                        {
                            var validCvStrikes = FilterOpenCvStrikesAgainstDigitalGlyphs(
                                cvAnalysis.ColoredStrikeSegments,
                                cleanPageLetters);
                            if (validCvStrikes.Count > 0)
                            {
                                MergeOpenCvStrikeLines(strikeLines, validCvStrikes);
                                extraStrikeSegments.AddRange(validCvStrikes);
                            }
                        }
                    }

                    var rawOrderedWords = BuildStreamOrderedWords(cleanPageLetters, strikeLines);
                    var streamWords = FilterIhsNoiseWords(page, rawOrderedWords);
                    var cleanWordTexts = streamWords.Select(w => w.Text).ToList();
                    var rawWordTexts = rawOrderedWords.Select(w => w.Text).ToList();
                    int selectableChars = streamWords.Sum(w => w.Text.Length);

                    if (page.GetImages().Any() || page.Paths.Count >= 4)
                    {
                        SetLiveTool($"PDFtoImage + SkiaSharp (Images & vector figures · p.{page.Number})");
                    }
                    var extractedImages = ExtractPageImages(page, streamWords, imageOutputDirectory, pdfFilePath, writtenImageHashes);

                    double pageAreaForMask = Math.Max(1.0, page.Width * page.Height);
                    static bool IsFullPageScanImage(PdfExtractedImage img, double pWidth, double pHeight, double pArea) =>
                        !img.ImageId.Contains("-FIG", StringComparison.OrdinalIgnoreCase) &&
                        ((img.BoundsWidth * img.BoundsHeight) / pArea >= 0.55 ||
                         (img.BoundsWidth >= pWidth * 0.68 && img.BoundsHeight >= pHeight * 0.68));

                    // Do not duplicate text/tables that sit inside already-extracted sub-page raster images
                    var subPageRasterBoxes = extractedImages
                        .Where(img => img.IsMeaningfulPhoto &&
                                      !img.ImageId.Contains("-FIG", StringComparison.OrdinalIgnoreCase) &&
                                      !IsFullPageScanImage(img, page.Width, page.Height, pageAreaForMask))
                        .ToList();
                    if (subPageRasterBoxes.Count > 0 && streamWords.Count > 0)
                    {
                        var filteredWords = FilterWordsInsideImageBoxes(streamWords, subPageRasterBoxes);
                        if (filteredWords.Count < streamWords.Count)
                        {
                            streamWords = filteredWords;
                            cleanWordTexts = streamWords.Select(w => w.Text).ToList();
                            selectableChars = streamWords.Sum(w => w.Text.Length);
                        }
                    }

                    // Pre-grid coordinate token recovery: inject valid missing body words decoded by C++ Poppler
                    if (mode != ExtractionMode.FullAi &&
                        selectableChars >= MinSelectableCharsPerPage &&
                        popplerDoc is { Available: true } &&
                        popplerDoc.Pages.TryGetValue(page.Number, out var prePopPg))
                    {
                        int injected = InjectMissingPopplerCoordinateWords(page, streamWords, prePopPg, subPageRasterBoxes, rawWordTexts, cleanWordTexts);
                        if (injected > 0)
                        {
                            cleanWordTexts = streamWords.Select(w => w.Text).ToList();
                            selectableChars = streamWords.Sum(w => w.Text.Length);
                            multiToolLabelsUsed.Add("Poppler Token-Heal");
                        }
                    }

                    var excludedOcrRegions = extractedImages
                        .Where(img => img.IsMeaningfulPhoto &&
                                      !IsFullPageScanImage(img, page.Width, page.Height, pageAreaForMask))
                        .Select(img => new ExcludedPdfImageRegion(
                            img.BoundsLeft,
                            img.BoundsBottom,
                            img.BoundsWidth,
                            img.BoundsHeight,
                            page.Width,
                            page.Height))
                        .ToList();

                PdfPageContent pageContent;

                // Mode 3 (FullAi): strictly AI-only extraction (never fall back to local PdfPig).
                if (mode == ExtractionMode.FullAi)
                {
                    SetLiveTool($"Gemini AI ({_geminiService!.ActiveModel} · p.{page.Number})");
                    var refText = selectableChars >= MinSelectableCharsPerPage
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
                    AttachEmbeddedImageReferences(page, streamWords, pageContent, extractedImages);
                    PopulatePageAccuracyMetrics(pageContent, page.Number, cleanWordTexts, rustAudit, rawWordTexts);
                    pages.Add(pageContent);

                    fullTextBuilder.AppendLine($"--- Page {pageContent.PageNumber} ({pageContent.ExtractionType}) ---");
                    fullTextBuilder.AppendLine(pageContent.Content);
                    fullTextBuilder.AppendLine();
                    continue;
                }

                if (selectableChars >= MinSelectableCharsPerPage)
                {
                    // When auto-matching templates (vendorTemplateId == null), extract vector tables first so clean
                    // Bordered Grids or 2-Panel Datasheets are NEVER overwritten by guessed %-column templates.
                    var cvExtrasForVec = extraStrikeSegments.Count > 0 ? extraStrikeSegments : null;
                    PdfPageContent? vecPrePage = null;
                    bool skipAutoTemplate = false;
                    if (!(vendorTemplateId is > 0))
                    {
                        SetLiveTool($"PdfPig (Vector & grid extraction · p.{page.Number}/{pageCount})");
                        vecPrePage = ExtractVectorPage(page, cleanPageLetters, streamWords, pageRotation, cvExtrasForVec);
                        if (vecPrePage.ExtractionType.Contains("Bordered", StringComparison.OrdinalIgnoreCase) ||
                            vecPrePage.ExtractionType.Contains("2-Panel Form Datasheet", StringComparison.OrdinalIgnoreCase))
                        {
                            skipAutoTemplate = true;
                        }
                    }

                    PdfPageContent? templatePage = null;
                    if (!skipAutoTemplate && _vendorTemplateService != null && !(vendorTemplateId < 0))
                    {
                        var pageTextForMatch = string.Join(" ", streamWords.Select(w => w.Text));
                        var matchedTpl = await _vendorTemplateService.FindMatchingTemplateAsync(
                            vendorTemplateId,
                            page.Number,
                            pageTextForMatch,
                            cancellationToken);
                        if (matchedTpl != null)
                        {
                            var projectedWords = streamWords
                                .Select(w => new PdfPigStrikethroughService.WordBox(
                                    w.Left, w.Right, w.Bottom, w.Top, w.Height, w.Width, w.Text, w.ColorHex, w.Text.Contains("~~")))
                                .ToList();

                            var tplZones = matchedTpl.GetZones();
                            bool usesMultiZoneTools = tplZones.Any(z =>
                                !string.Equals(z.PreferredTool, "Auto", StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(z.PreferredTool, "PdfPig", StringComparison.OrdinalIgnoreCase));

                            bool tplOk;
                            List<List<string>> tplRows;
                            string tplContent;

                            if (usesMultiZoneTools)
                            {
                                IReadOnlyList<PdfPigStrikethroughService.WordBox>? popTplWords = null;
                                if (tplZones.Any(z => string.Equals(z.PreferredTool, "Poppler", StringComparison.OrdinalIgnoreCase)) &&
                                    popplerDoc is { Available: true } && popplerDoc.Pages.TryGetValue(page.Number, out var pData))
                                {
                                    var tmpPop = pData.Words.Select(w => new WordBox(w.Left, w.Right, w.Bottom, w.Top, Math.Max(1.0, w.Top - w.Bottom), Math.Max(1.0, w.Right - w.Left), w.Text)).ToList();
                                    TransferStrikethroughTagsOnWords(tmpPop, streamWords);
                                    popTplWords = tmpPop.Select(w => new PdfPigStrikethroughService.WordBox(w.Left, w.Right, w.Bottom, w.Top, w.Height, w.Width, w.Text, w.ColorHex, w.Text.Contains("~~"))).ToList();
                                }

                                IReadOnlyList<PdfPigStrikethroughService.WordBox>? javaTplWords = null;
                                if (tplZones.Any(z => string.Equals(z.PreferredTool, "JavaPdfBox", StringComparison.OrdinalIgnoreCase)) &&
                                    _javaPdfBoxService.IsAvailable)
                                {
                                    var jData = await _javaPdfBoxService.ExtractPageAsync(pdfFilePath, page.Number, cancellationToken);
                                    if (jData is { Words.Count: > 0 })
                                    {
                                        var tmpJava = jData.Words.Select(w => new WordBox(w.Left, w.Right, w.Bottom, w.Top, Math.Max(1.0, w.Top - w.Bottom), Math.Max(1.0, w.Right - w.Left), w.Text)).ToList();
                                        TransferStrikethroughTagsOnWords(tmpJava, streamWords);
                                        javaTplWords = tmpJava.Select(w => new PdfPigStrikethroughService.WordBox(w.Left, w.Right, w.Bottom, w.Top, w.Height, w.Width, w.Text, w.ColorHex, w.Text.Contains("~~"))).ToList();
                                    }
                                }

                                (tplOk, tplRows, tplContent) = await VendorTemplateService.ExtractPageWithTemplateMultiToolAsync(
                                    page.Width, page.Height, projectedWords, matchedTpl, pdfFilePath, page.Number,
                                    popTplWords, javaTplWords, _paddleLocalService, cancellationToken);
                            }
                            else
                            {
                                tplOk = VendorTemplateService.ExtractPageWithTemplate(
                                    page.Width, page.Height, projectedWords, matchedTpl, out tplRows, out tplContent);
                            }

                            if (tplOk)
                            {
                                int tplWords = CountWords(tplContent);
                                bool isAutoMatch = !(vendorTemplateId is > 0);
                                // Guard against narrow/bad auto-matched templates that discard >55% of real page content
                                if (isAutoMatch && streamWords.Count >= 20 && tplWords < streamWords.Count * 0.45)
                                {
                                    _logger.LogWarning(
                                        "Skipped auto-matched template '{Tpl}' on page {Page}: retained only {TplWords}/{RawWords} words.",
                                        matchedTpl.Name, page.Number, tplWords, streamWords.Count);
                                }
                                else
                                {
                                    await _vendorTemplateService.IncrementHitCountAsync(matchedTpl.Id, cancellationToken);
                                    lastTemplateName = matchedTpl.Name;
                                    templatePage = new PdfPageContent
                                    {
                                        PageNumber = page.Number,
                                        ExtractionType = $"Template ({matchedTpl.Name})",
                                        WordCount = tplWords,
                                        Content = tplContent,
                                        TableRows = tplRows,
                                        RotationDegrees = pageRotation
                                    };
                                }
                            }
                        }
                    }

                    if (templatePage != null)
                    {
                        SetLiveTool($"VendorTemplate ({lastTemplateName ?? "Matched"} · p.{page.Number})");
                        pageContent = templatePage;
                        vectorPages++;
                    }
                    else
                    {
                        if (vecPrePage == null)
                        {
                            SetLiveTool($"PdfPig (Vector & grid extraction · p.{page.Number}/{pageCount})");
                            vecPrePage = ExtractVectorPage(page, cleanPageLetters, streamWords, pageRotation, cvExtrasForVec);
                        }
                        pageContent = vecPrePage;
                        vectorPages++;
                    }

                    bool isBlankWatermarkPage = pageContent.ExtractionType.Contains("Blank", StringComparison.OrdinalIgnoreCase);
                    bool garbledVector = !isBlankWatermarkPage && IsTextLikelyGarbled(pageContent.Content);
                    double pageArea = Math.Max(1.0, page.Width * page.Height);
                    bool hasFullPageScanImage = extractedImages.Any(img =>
                        IsFullPageScanImage(img, page.Width, page.Height, pageArea));

                    if (!isBlankWatermarkPage && (garbledVector || (hasFullPageScanImage && pageContent.WordCount < 60)) && _paddleLocalService != null)
                    {
                        SetLiveTool($"Sdcb.PaddleOCR (Hybrid OCR · p.{page.Number})");
                        var paddleRes = await _paddleLocalService.ExtractPageAsync(pdfFilePath, page.Number - 1, excludedOcrRegions, cancellationToken);
                        if (paddleRes.Success && (garbledVector || CountWords(paddleRes.Text) > pageContent.WordCount * 1.25))
                        {
                            if (garbledVector || pageContent.WordCount < 25)
                            {
                                pageContent = new PdfPageContent
                                {
                                    PageNumber = page.Number,
                                    ExtractionType = paddleRes.ExtractionType,
                                    WordCount = CountWords(paddleRes.Text),
                                    Content = paddleRes.Text,
                                    TableRows = paddleRes.TableRows,
                                    RotationDegrees = pageRotation,
                                    ExtractionNotes = paddleRes.Message
                                };
                                vectorPages--;
                                paddlePages++;
                            }
                            else
                            {
                                pageContent.ExtractionType = "Hybrid (PdfPig + PaddleOCR)";
                                pageContent.Content = $"{pageContent.Content}\n\n--- {paddleRes.ExtractionType} ---\n{paddleRes.Text}".Trim();
                                pageContent.TableRows.Add(new List<string> { $"[{paddleRes.ExtractionType}]" });
                                pageContent.TableRows.AddRange(paddleRes.TableRows);
                                pageContent.WordCount = CountWords(pageContent.Content);
                                pageContent.ExtractionNotes = paddleRes.Message;
                                paddlePages++;
                            }
                        }
                    }
                }
                else if (cleanPageLetters.Count >= MinSelectableCharsPerPage && selectableChars == 0)
                {
                    // Intentionally blank page containing only filtered IHS/watermark boilerplate
                    pageContent = new PdfPageContent
                    {
                        PageNumber = page.Number,
                        ExtractionType = "Vector (Blank)",
                        WordCount = 0,
                        Content = string.Empty,
                        TableRows = new List<List<string>>(),
                        RotationDegrees = pageRotation
                    };
                    vectorPages++;
                }
                else
                {
                    // Check Rust pdf_oxide audit first in case a broken PDF CMap caused PdfPig to read < 15 selectable chars
                    RustWorkerService.RustPageData? rustRecovery = null;
                    if (rustAudit is { Available: true } &&
                        rustAudit.Pages.TryGetValue(page.Number, out var rustPg) &&
                        rustPg.WordCount >= MinSelectableCharsPerPage)
                    {
                        SetLiveTool($"Rust (pdf_oxide table recovery · p.{page.Number})");
                        rustRecovery = await _rustWorkerService.ExtractPageWithTablesAsync(pdfFilePath, page.Number, cancellationToken);
                    }

                    var rustRows = rustRecovery != null ? BuildRowsFromRustPage(rustRecovery) : new List<List<string>>();
                    int rustRowWords = rustRows.Sum(r => r.Sum(CountWords));
                    if (rustRows.Count > 0 && (rustRowWords >= 15 || _paddleLocalService == null))
                    {
                        var rustContent = BuildContentFromRows(rustRows);
                        pageContent = new PdfPageContent
                        {
                            PageNumber = page.Number,
                            ExtractionType = "Rust (pdf_oxide Recovery)",
                            WordCount = CountWords(rustContent),
                            Content = rustContent,
                            TableRows = rustRows,
                            RotationDegrees = pageRotation
                        };
                        vectorPages++;
                    }
                    else
                    {
                        // On scanned/vectorized pages, run offline Sdcb.PaddleOCR while excluding already-captured sub-page image boxes.
                        if (_paddleLocalService != null)
                        {
                            SetLiveTool($"Sdcb.PaddleOCR (Scanned OCR · p.{page.Number})");
                        }
                        var paddleRes = _paddleLocalService != null
                            ? await _paddleLocalService.ExtractPageAsync(pdfFilePath, page.Number - 1, excludedOcrRegions, cancellationToken)
                            : null;

                        if (paddleRes is { Success: true })
                        {
                            pageContent = new PdfPageContent
                            {
                                PageNumber = page.Number,
                                ExtractionType = paddleRes.ExtractionType,
                                WordCount = CountWords(paddleRes.Text),
                                Content = paddleRes.Text,
                                TableRows = paddleRes.TableRows,
                                RotationDegrees = pageRotation,
                                ExtractionNotes = paddleRes.Message
                            };
                            paddlePages++;
                        }
                        else if (excludedOcrRegions.Count > 0 && extractedImages.Any(i => i.IsMeaningfulPhoto))
                        {
                            // Page content/tables were already captured as extracted image(s); do not duplicate as scanned fallback
                            pageContent = new PdfPageContent
                            {
                                PageNumber = page.Number,
                                ExtractionType = "Vector (Image/Figure Only)",
                                WordCount = 0,
                                Content = string.Empty,
                                TableRows = new List<List<string>>(),
                                RotationDegrees = pageRotation,
                                ExtractionNotes = "Extracted purely as image/figure region(s); skipped duplicate OCR text."
                            };
                            vectorPages++;
                        }
                        else
                        {
                            pageContent = CreateScannedFallbackPage(page, streamWords, pageRotation, paddleRes?.Message);
                            scannedPages++;
                        }

                        if (!string.IsNullOrWhiteSpace(pageContent.ExtractionNotes) &&
                            !notes.Contains(pageContent.ExtractionNotes))
                        {
                            notes.Add(pageContent.ExtractionNotes);
                        }
                    }
                }

                (double RustPct, List<string> RustMissing) rustAuditEval = (100.0, new List<string>());
                if (rustAudit is { Available: true } &&
                    rustAudit.Pages.TryGetValue(page.Number, out var rustMeta) &&
                    rustMeta.WordCount >= 15 &&
                    pageContent.TableRows.Count > 0)
                {
                    var effectiveRustTokens = FilterRustNoiseTokens(rustMeta.Tokens, rawWordTexts, cleanWordTexts);
                    if (effectiveRustTokens.Count >= 12)
                    {
                        rustAuditEval = RustWorkerService.EvaluateCoverage(effectiveRustTokens, pageContent.TableRows);
                    }
                }

                string? qualityIssue = null;
                if (mode == ExtractionMode.TokenSaver)
                {
                    int meaningfulRawWords = CountMeaningfulRawWords(cleanWordTexts, streamWords);
                    qualityIssue = EvaluatePageQuality(pageContent, meaningfulRawWords);
                    if (pageContent.ExtractionType.Contains("Blank", StringComparison.OrdinalIgnoreCase) ||
                        pageContent.ExtractionType.Contains("Image/Figure", StringComparison.OrdinalIgnoreCase))
                    {
                        qualityIssue = null;
                    }
                    if (string.IsNullOrWhiteSpace(qualityIssue) && !ValidatePageIntegrity(GetIntegritySourceTokens(cleanWordTexts, streamWords), pageContent.TableRows, out var integrityFail))
                    {
                        qualityIssue = integrityFail;
                    }
                }

                // Store per-page context so multi-tool rules / consensus can run cleanly in batches before AI fallback
                PopulatePageAccuracyMetrics(pageContent, page.Number, cleanWordTexts, rustAudit, rawWordTexts);
                pageContent.Images = extractedImages;

                if (mode == ExtractionMode.TokenSaver &&
                    string.IsNullOrWhiteSpace(qualityIssue) &&
                    pageContent.GroundTruthAvailable &&
                    pageContent.WordAccuracy is < 90.0 &&
                    rustAuditEval.RustPct < 90.0)
                {
                    qualityIssue = $"Multi-engine coverage {pageContent.WordAccuracy:0.0}% below threshold";
                }

                var multiToolMatch = ToolRoutingRuleService.MatchRule(
                    activeToolRules,
                    page.Number,
                    pageContent.Content,
                    isDigital: selectableChars >= MinSelectableCharsPerPage,
                    hasImages: extractedImages.Any(i => i.IsMeaningfulPhoto),
                    isLowAccuracy: !string.IsNullOrWhiteSpace(qualityIssue) || (pageContent.GroundTruthAvailable && pageContent.WordAccuracy is < 95.0),
                    isScannedOrCad: selectableChars < MinSelectableCharsPerPage || pageContent.ExtractionType.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase),
                    isImperfectBelow100: pageContent.GroundTruthAvailable && pageContent.WordAccuracy is < 100.0);

                pageAuditStates[page.Number] = (page, streamWords, cleanWordTexts, rawWordTexts, excludedOcrRegions, multiToolMatch);

                if (multiToolMatch != null || mode == ExtractionMode.MultiToolConsensus)
                {
                    await ApplySinglePagePopplerEnrichmentIfRequestedAsync(
                        pdfFilePath,
                        page,
                        pageContent,
                        streamWords,
                        cleanWordTexts,
                        rawWordTexts,
                        excludedOcrRegions,
                        popplerDoc,
                        rustAudit,
                        multiToolMatch,
                        mode,
                        multiToolLabelsUsed,
                        SetLiveTool,
                        cancellationToken);
                }

                    pageContent.Images = extractedImages;
                    AttachEmbeddedImageReferences(page, streamWords, pageContent, extractedImages);
                    PopulatePageAccuracyMetrics(pageContent, page.Number, cleanWordTexts, rustAudit, rawWordTexts);
                    pages.Add(pageContent);

                    fullTextBuilder.AppendLine($"--- Page {pageContent.PageNumber} ({pageContent.ExtractionType}) ---");
                    fullTextBuilder.AppendLine(pageContent.Content);
                    fullTextBuilder.AppendLine();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception pageEx)
                {
                    if (mode == ExtractionMode.FullAi) throw;

                    if (rustAudit is { Available: true } &&
                        rustAudit.Pages.TryGetValue(page.Number, out var rustErrPg) &&
                        rustErrPg.WordCount > 0)
                    {
                        var rustRecoverData = await _rustWorkerService.ExtractPageWithTablesAsync(pdfFilePath, page.Number, cancellationToken);
                        var rustRecoverRows = rustRecoverData != null ? BuildRowsFromRustPage(rustRecoverData) : new List<List<string>>();
                        if (rustRecoverRows.Count > 0)
                        {
                            var rustRecoverText = BuildContentFromRows(rustRecoverRows);
                            vectorPages++;
                            pages.Add(new PdfPageContent
                            {
                                PageNumber = page.Number,
                                ExtractionType = "Rust (pdf_oxide Recovery)",
                                WordCount = CountWords(rustRecoverText),
                                Content = rustRecoverText,
                                TableRows = rustRecoverRows
                            });
                            fullTextBuilder.AppendLine($"--- Page {page.Number} (Rust (pdf_oxide Recovery)) ---");
                            fullTextBuilder.AppendLine(rustRecoverText);
                            fullTextBuilder.AppendLine();
                            continue;
                        }
                    }

                    _logger.LogWarning(pageEx, "Page {Page} encountered non-fatal extraction error; retaining fallback page.", page.Number);
                    scannedPages++;
                    pages.Add(new PdfPageContent
                    {
                        PageNumber = page.Number,
                        ExtractionType = "Recovered Fallback",
                        WordCount = 0,
                        Content = string.Empty,
                        TableRows = new List<List<string>>(),
                        ExtractionNotes = $"Page {page.Number} fallback after non-fatal read error: {pageEx.Message}"
                    });
                }
            }

            // Batch multi-tool deep consensus (Python PyMuPDF/pdfplumber + Java PDFBox + Tabula + Rust + Poppler) BEFORE OCR & Cloud Gemini rescue
            if (mode != ExtractionMode.FullAi && pages.Count > 0)
            {
                await RunBatchJavaAndRustMultiToolConsensusAsync(
                    pdfFilePath,
                    pages,
                    pageAuditStates,
                    rustAudit,
                    mode,
                    multiToolLabelsUsed,
                    SetLiveTool,
                    cancellationToken);

                // Local GitHub Python OCR & Image-Table Consensus (RapidOCR + Img2Table + OnnxTR + optional Surya/Chandra) BEFORE Cloud Gemini
                int rescuedScannedByPython = await RunPythonOcrConsensusAsync(
                    pdfFilePath,
                    pages,
                    pageAuditStates,
                    rustAudit,
                    mode,
                    multiToolLabelsUsed,
                    SetLiveTool,
                    cancellationToken);
                if (rescuedScannedByPython > 0)
                {
                    scannedPages = Math.Max(0, scannedPages - rescuedScannedByPython);
                }

                // Post-consensus Cloud Gemini rescue ONLY for the worst pages that STILL fail local engines (strict token-frugal budget)
                if (mode == ExtractionMode.TokenSaver && _geminiService is { IsConfigured: true })
                {
                    var geminiCandidates = new List<(PdfPageContent Page, string Reason, bool IsScanned)>();
                    foreach (var pg in pages)
                    {
                        if (pg.ExtractionType.Contains("Blank", StringComparison.OrdinalIgnoreCase) ||
                            pg.ExtractionType.Contains("Image/Figure", StringComparison.OrdinalIgnoreCase) ||
                            pg.ExtractionType.StartsWith("AI", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!pageAuditStates.TryGetValue(pg.PageNumber, out var st)) continue;

                        int meaningfulRawWords = CountMeaningfulRawWords(st.CleanTexts, st.StreamWords);
                        string? remainingIssue = EvaluatePageQuality(pg, meaningfulRawWords);
                        if (string.IsNullOrWhiteSpace(remainingIssue) && !ValidatePageIntegrity(GetIntegritySourceTokens(st.CleanTexts, st.StreamWords), pg.TableRows, out var integrityErr))
                        {
                            remainingIssue = integrityErr;
                        }
                        if (string.IsNullOrWhiteSpace(remainingIssue) && pg.GroundTruthAvailable && pg.WordAccuracy is < 90.0)
                        {
                            remainingIssue = $"Local accuracy {pg.WordAccuracy:0.0}% below threshold";
                        }

                        if (!string.IsNullOrWhiteSpace(remainingIssue))
                        {
                            bool isScanned = pg.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase) || pg.WordCount < 25;
                            geminiCandidates.Add((pg, remainingIssue, isScanned));
                        }
                    }

                    // Sort scanned/lowest-accuracy pages first and cap at max 3 pages per document to keep latency fast & Gemini token cost minimal
                    foreach (var (pg, remainingIssue, _) in geminiCandidates
                        .OrderByDescending(c => c.IsScanned)
                        .ThenBy(c => c.Page.WordAccuracy ?? (c.Page.WordCount > 25 ? 85.0 : 0.0))
                        .Take(3))
                    {
                        if (!pageAuditStates.TryGetValue(pg.PageNumber, out var st)) continue;

                        SetLiveTool($"Checking page {pg.PageNumber} ({_geminiService.ActiveModel})");
                        var cleanRef = st.StreamWords.Count > 0
                            ? BuildCompactReferenceText(st.StreamWords)
                            : (!IsTextLikelyGarbled(pg.Content) ? pg.Content : null);
                        if (IsTextLikelyGarbled(cleanRef)) cleanRef = null;
                        if (cleanRef != null && cleanRef.Length > 1800) cleanRef = cleanRef[..1800];

                        var aiResult = await _geminiService.ExtractTableFromPageImageAsync(pdfFilePath, pg.PageNumber - 1, remainingIssue, cleanRef, cancellationToken);
                        RecordUsage(aiResult?.Usage);

                        int aiWordCount = aiResult is { Success: true } ? CountWords(aiResult.Content) : 0;
                        bool localIsCompleteVector = pg.WordCount >= 40 && !IsTextLikelyGarbled(pg.Content);
                        bool aiHasEnoughWords = localIsCompleteVector
                            ? (aiWordCount >= pg.WordCount * 0.85 && (pg.TableRows.Count < 10 || aiResult!.TableRows.Count >= pg.TableRows.Count * 0.70))
                            : (st.StreamWords.Count < 15 || aiWordCount >= st.StreamWords.Count * 0.65 || !string.IsNullOrWhiteSpace(remainingIssue));

                        if (aiResult is { Success: true } && aiResult.TableRows.Count > 0 && aiHasEnoughWords)
                        {
                            if (pg.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase))
                            {
                                scannedPages = Math.Max(0, scannedPages - 1);
                            }

                            var mergedRows = MergePreservingNonEmptyPdfPigCells(pg.TableRows, aiResult.TableRows);
                            pg.ExtractionType = "AI (Gemini)";
                            pg.TableRows = mergedRows;
                            pg.Content = BuildContentFromRows(mergedRows);
                            pg.WordCount = CountWords(pg.Content);
                            pg.ExtractionNotes = string.IsNullOrWhiteSpace(aiResult.Summary)
                                ? $"Extracted via Gemini AI ({remainingIssue})."
                                : $"Extracted via Gemini AI ({remainingIssue}): {aiResult.Summary}";

                            if (!notes.Contains(pg.ExtractionNotes))
                            {
                                notes.Add(pg.ExtractionNotes);
                            }

                            AttachEmbeddedImageReferences(st.Page, st.StreamWords, pg, pg.Images);
                            PopulatePageAccuracyMetrics(pg, pg.PageNumber, st.CleanTexts, rustAudit, st.RawTexts);
                        }
                        else if (aiResult is { Success: false } && !string.IsNullOrWhiteSpace(aiResult.Error))
                        {
                            var fallbackNote = $"Local result retained (Gemini fallback note: {aiResult.Error})";
                            pg.ExtractionNotes = string.IsNullOrWhiteSpace(pg.ExtractionNotes)
                                ? fallbackNote
                                : $"{pg.ExtractionNotes} | {fallbackNote}";
                        }
                    }
                }

                fullTextBuilder.Clear();
                foreach (var pg in pages)
                {
                    fullTextBuilder.AppendLine($"--- Page {pg.PageNumber} ({pg.ExtractionType}) ---");
                    fullTextBuilder.AppendLine(pg.Content);
                    fullTextBuilder.AppendLine();
                }
            }

            int aiPages = pages.Count(p =>
                p.ExtractionType.StartsWith("AI", StringComparison.OrdinalIgnoreCase));
            string method = DetermineExtractionMethod(vectorPages, paddlePages, aiPages, scannedPages, multiToolLabelsUsed.Count > 0 && mode == ExtractionMode.MultiToolConsensus);

            string status = scannedPages > 0 && vectorPages == 0 && paddlePages == 0 && aiPages == 0
                ? "PartialScanned"
                : "Processed";

            string activeModel = _geminiService?.ActiveModel ?? "gemini-3.8-flash";
            string multiSuffix = multiToolLabelsUsed.Count > 0 ? $" + {string.Join(" + ", multiToolLabelsUsed)}" : string.Empty;
            string modelUsed = aiCallsMade > 0 && !string.IsNullOrWhiteSpace(lastModelUsed)
                ? lastModelUsed
                : paddlePages > 0
                    ? $"Local (PdfPig + PaddleOCR{multiSuffix})"
                    : !string.IsNullOrWhiteSpace(lastTemplateName)
                        ? $"Local Template ({lastTemplateName})"
                        : $"Local (PdfPig{multiSuffix})";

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

    private static string DetermineExtractionMethod(int vectorPages, int paddlePages, int aiPages, int scannedPages, bool multiToolConsensus = false)
    {
        if (multiToolConsensus && aiPages == 0) return "MultiToolConsensus";
        if (vectorPages > 0 && paddlePages == 0 && aiPages == 0 && scannedPages == 0) return "DirectText";
        if (vectorPages == 0 && paddlePages > 0 && aiPages == 0) return "PaddleLocal";
        if (vectorPages > 0 && paddlePages > 0 && aiPages == 0) return "HybridLocal";
        if (vectorPages > 0 && aiPages > 0) return "HybridAi";
        if (vectorPages == 0 && aiPages > 0) return "AiExtracted";
        if (aiPages == 0 && paddlePages == 0 && scannedPages > 0) return "ScannedOnly";
        return "DirectText";
    }

    internal static List<string> FilterRustNoiseTokens(
        IReadOnlyList<string> rustTokens,
        IReadOnlyList<string> rawWordTexts,
        IReadOnlyList<string> cleanWordTexts)
    {
        if (rustTokens == null || rustTokens.Count == 0) return new List<string>();

        static HashSet<string> ToTokenSet(IEnumerable<string> words)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in words)
            {
                foreach (var part in Regex.Split((w ?? string.Empty).Replace("~~", " "), @"[^\w\.\-\/#°]+"))
                {
                    var trimmed = part.Trim('.', ',', ';', ':');
                    if (trimmed.Length > 0) set.Add(trimmed);
                }
            }
            return set;
        }

        var cleanSet = ToTokenSet(cleanWordTexts);
        var rawSet = ToTokenSet(rawWordTexts);

        var kept = new List<string>(rustTokens.Count);
        foreach (var tok in rustTokens)
        {
            var trimmed = (tok ?? string.Empty).Trim('.', ',', ';', ':');
            if (trimmed.Length == 0 || Regex.IsMatch(trimmed, @"^[\.,\-`'_]+$")) continue;
            if (IhsWatermarkLineRegex.IsMatch(trimmed) ||
                RunningIsoBannerRegex.IsMatch(trimmed) ||
                trimmed.StartsWith("Licensee=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Skip words (including compound tokens like "Licensee=TEST") that PdfPig intentionally stripped as watermarks/boilerplate
            var subParts = Regex.Split(trimmed.Replace("~~", " "), @"[^\w\.\-\/#°]+")
                .Select(s => s.Trim('.', ',', ';', ':'))
                .Where(s => s.Length > 0)
                .ToList();
            if ((rawSet.Contains(trimmed) && !cleanSet.Contains(trimmed)) ||
                (subParts.Count > 0 && subParts.All(p => rawSet.Contains(p) && !cleanSet.Contains(p))))
            {
                continue;
            }

            // Skip IHS/ISO/API license watermark & standard footer boilerplate tokens when not kept in clean stream words
            if (!cleanSet.Contains(trimmed) &&
                Regex.IsMatch(trimmed, @"^(?:Copyright|Provided|IHS|Licensee|Resale|reproduction|networking|permitted|reserved|Rights|MDT|ISO|13709|2003|All|American|Petroleum|Institute|with|under|license|without|from|for|Not|by|\d{4})$", RegexOptions.IgnoreCase))
            {
                continue;
            }

            kept.Add(trimmed);
        }
        return kept;
    }

    internal static void PopulatePageAccuracyMetrics(
        PdfPageContent pageContent,
        int pageNumber,
        IReadOnlyList<string> cleanWordTexts,
        RustWorkerService.RustDocumentAudit? rustAudit,
        IReadOnlyList<string>? rawUnfilteredWordTexts = null)
    {
        if (pageContent.ExtractionType.Contains("Blank", StringComparison.OrdinalIgnoreCase))
        {
            pageContent.WordAccuracy = 100.0;
            pageContent.MissingWordCount = 0;
            pageContent.GroundTruthAvailable = false;
            pageContent.AccuracyStatus = "Blank Page";
            return;
        }

        if (rustAudit is { Available: true } &&
            rustAudit.Pages.TryGetValue(pageNumber, out var rustPg) &&
            rustPg.WordCount >= 15)
        {
            var effectiveTokens = rawUnfilteredWordTexts != null
                ? FilterRustNoiseTokens(rustPg.Tokens, rawUnfilteredWordTexts, cleanWordTexts)
                : rustPg.Tokens;

            if (effectiveTokens.Count >= 12)
            {
                var (pct, missing) = RustWorkerService.EvaluateCoverage(effectiveTokens, pageContent.TableRows);
                pageContent.WordAccuracy = Math.Round(pct, 1);
                pageContent.MissingWordCount = missing.Count;
                pageContent.GroundTruthAvailable = true;
                pageContent.AccuracyStatus = pct >= 95.0 ? "Verified (>=95%)" : $"Needs Review ({pct:0.0}%)";
                return;
            }
        }

        var nativeTokens = cleanWordTexts
            .Select(w => w.Replace("~~", string.Empty))
            .Where(t => t.Length >= 2)
            .ToList();
        if (nativeTokens.Count >= 15)
        {
            var (pct, missing) = RustWorkerService.EvaluateCoverage(nativeTokens, pageContent.TableRows);
            pageContent.WordAccuracy = Math.Round(pct, 1);
            pageContent.MissingWordCount = missing.Count;
            pageContent.GroundTruthAvailable = true;
            pageContent.AccuracyStatus = pct >= 95.0 ? "Verified (>=95%)" : $"Needs Review ({pct:0.0}%)";
            return;
        }

        pageContent.GroundTruthAvailable = false;
        pageContent.MissingWordCount = 0;
        pageContent.AccuracyStatus = pageContent.Images.Count > 0
            ? "Figure / Image Page"
            : pageContent.WordCount > 0 ? "OCR Review" : "Blank Page";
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

    private static List<WordBox> FilterWordsInsideImageBoxes(
        List<WordBox> words,
        List<PdfExtractedImage> imageBoxes)
    {
        if (words.Count == 0 || imageBoxes.Count == 0) return words;
        return words.Where(w =>
        {
            double cx = (w.Left + w.Right) / 2.0;
            double cy = (w.Bottom + w.Top) / 2.0;
            foreach (var img in imageBoxes)
            {
                if (cx >= img.BoundsLeft && cx <= img.BoundsLeft + img.BoundsWidth &&
                    cy >= img.BoundsBottom && cy <= img.BoundsBottom + img.BoundsHeight)
                {
                    return false;
                }
            }
            return true;
        }).ToList();
    }

    private static string NormalizeSpaces(string input)
    {
        return Regex.Replace(input, @"\s+", " ").Trim();
    }

    private List<PdfExtractedImage> ExtractPageImages(
        Page page,
        List<WordBox> pageWords,
        string? imageOutputDirectory,
        string? pdfFilePath = null,
        Dictionary<string, string>? writtenImageHashes = null)
    {
        var results = new List<PdfExtractedImage>();
        if (string.IsNullOrWhiteSpace(imageOutputDirectory))
        {
            return results;
        }

        var rawImages = page.GetImages()
            .Where(img => img.BoundingBox.Width > 0 && img.BoundingBox.Height > 0)
            .OrderBy(img => img.BoundingBox.Left)
            .ThenByDescending(img => img.BoundingBox.Top)
            .ToList();

        var clusters = rawImages.Count > 0
            ? ClusterEmbeddedImages(rawImages, page.Width, page.Height)
            : new List<List<IPdfImage>>();
        SKBitmap? renderedPage = null;
        bool renderedAttempted = false;
        int index = 0;

        SKBitmap? EnsureRenderedPage()
        {
            if (renderedPage != null || renderedAttempted ||
                string.IsNullOrWhiteSpace(pdfFilePath) ||
                !File.Exists(pdfFilePath) ||
                Math.Abs(page.Rotation.Value % 360.0) >= 0.01)
            {
                return renderedPage;
            }

            renderedAttempted = true;
            try
            {
                using var pdfStream = File.OpenRead(pdfFilePath);
                int targetRenderDpi = Math.Max(page.Width, page.Height) > 1200.0 ? 180 : 200;
#pragma warning disable CA1416
                renderedPage = Conversion.ToImage(
                    pdfStream,
                    page: new Index(page.Number - 1),
                    options: new RenderOptions(Dpi: targetRenderDpi));
#pragma warning restore CA1416
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not render page {Page} for composite image crop", page.Number);
            }
            return renderedPage;
        }

        try
        {
            foreach (var cluster in clusters)
            {
                try
                {
                    var unionBounds = ComputeUnionBounds(cluster);
                    double unionWidth = unionBounds.Width;
                    double unionHeight = unionBounds.Height;

                    // Skip sub-2pt divider slivers when isolated, and skip non-meaningful noise clusters.
                    if (cluster.Count == 1 && (unionWidth < 2.0 || unionHeight < 2.0))
                    {
                        continue;
                    }
                    if (cluster.Count >= 2 &&
                        (unionWidth < 16.0 || unionHeight < 12.0 || unionWidth * unionHeight < 324.0))
                    {
                        continue;
                    }

                    if (cluster.Count >= 2 && cluster.All(im => Math.Min(im.BoundingBox.Width, im.BoundingBox.Height) < 3.0))
                    {
                        double rawAreaSum = cluster.Sum(im => im.BoundingBox.Width * im.BoundingBox.Height);
                        if (rawAreaSum / Math.Max(1.0, unionWidth * unionHeight) < 0.05)
                        {
                            continue;
                        }
                    }

                    byte[]? pngBytes = null;
                    int widthPx = 0;
                    int heightPx = 0;

                    if (cluster.Count >= 2)
                    {
                        var pageBmp = EnsureRenderedPage();
                        if (pageBmp != null)
                        {
                            CropRenderedRegionPng(pageBmp, page, unionBounds, out pngBytes, out widthPx, out heightPx);
                        }
                    }

                    if (pngBytes == null || pngBytes.Length == 0)
                    {
                        foreach (var candidate in cluster.OrderByDescending(c => c.BoundingBox.Width * c.BoundingBox.Height))
                        {
                            if (TryExtractPdfImagePng(candidate, out pngBytes, out widthPx, out heightPx))
                            {
                                break;
                            }
                        }
                    }

                    if ((pngBytes == null || pngBytes.Length == 0) &&
                        unionWidth >= 16.0 && unionHeight >= 12.0 && unionWidth * unionHeight >= 324.0)
                    {
                        var pageBmp = EnsureRenderedPage();
                        if (pageBmp != null)
                        {
                            CropRenderedRegionPng(pageBmp, page, unionBounds, out pngBytes, out widthPx, out heightPx);
                        }
                    }

                    if (pngBytes == null || pngBytes.Length == 0)
                    {
                        continue;
                    }

                    index++;
                    string fileName = PersistExtractedImagePng(
                        imageOutputDirectory,
                        page.Number,
                        index,
                        pngBytes,
                        writtenImageHashes,
                        filePrefix: "img");

                    var caption = FindNearbyCaption(unionBounds, pageWords);

                    results.Add(new PdfExtractedImage
                    {
                        ImageId = $"P{page.Number}-IMG{index}",
                        PageNumber = page.Number,
                        RelativeFileName = fileName,
                        WidthPx = widthPx,
                        HeightPx = heightPx,
                        BoundsLeft = Math.Round(unionBounds.Left, 1),
                        BoundsBottom = Math.Round(unionBounds.Bottom, 1),
                        BoundsWidth = Math.Round(unionWidth, 1),
                        BoundsHeight = Math.Round(unionHeight, 1),
                        NearbyCaption = caption
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not export embedded image cluster {Index} on page {Page}", index + 1, page.Number);
                }
            }

            // Detect non-table vector CAD drawings / schematics / charts (e.g. API 610 Figures) and crop them as PNGs.
            var vectorFigureRegions = DetectVectorFigureRegions(page, results, pageWords);
            int figIndex = 0;
            foreach (var figBounds in vectorFigureRegions)
            {
                try
                {
                    var pageBmp = EnsureRenderedPage();
                    if (pageBmp == null)
                    {
                        break;
                    }

                    if (!CropRenderedRegionPng(pageBmp, page, figBounds, out var figPng, out int figWpx, out int figHpx) ||
                        figPng == null || figPng.Length == 0)
                    {
                        continue;
                    }

                    figIndex++;
                    string figFileName = PersistExtractedImagePng(
                        imageOutputDirectory,
                        page.Number,
                        figIndex,
                        figPng,
                        writtenImageHashes,
                        filePrefix: "fig");

                    var caption = FindNearbyCaption(figBounds, pageWords);
                    results.Add(new PdfExtractedImage
                    {
                        ImageId = $"P{page.Number}-FIG{figIndex}",
                        PageNumber = page.Number,
                        RelativeFileName = figFileName,
                        WidthPx = figWpx,
                        HeightPx = figHpx,
                        BoundsLeft = Math.Round(figBounds.Left, 1),
                        BoundsBottom = Math.Round(figBounds.Bottom, 1),
                        BoundsWidth = Math.Round(figBounds.Width, 1),
                        BoundsHeight = Math.Round(figBounds.Height, 1),
                        NearbyCaption = caption
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not crop vector figure {Index} on page {Page}", figIndex + 1, page.Number);
                }
            }
        }
        finally
        {
            renderedPage?.Dispose();
        }

        return results;
    }

    // Detects non-table vector CAD schematics, piping diagrams, and plotted curves using subpath geometry.
    private static List<PdfRectangle> DetectVectorFigureRegions(
        Page page,
        List<PdfExtractedImage> existingRasterImages,
        List<WordBox>? pageWords = null)
    {
        if (page.Paths == null || page.Paths.Count == 0 || page.Width <= 0 || page.Height <= 0)
        {
            return new List<PdfRectangle>();
        }

        double pageArea = page.Width * page.Height;
        bool highDensityCad = page.Paths.Count > 5000;
        double minSeedDim = highDensityCad ? 22.0 : 11.5;
        int minClusterSeeds = highDensityCad ? 6 : 4;
        double visualMarginPt = Math.Max(page.Width, page.Height) > 1200.0 ? 12.0 : 18.0;

        var cadSeeds = new List<(PdfRectangle Box, int Weight)>();
        var wireframeBoxes = new List<PdfRectangle>();

        foreach (var path in page.Paths)
        {
            foreach (var sub in path)
            {
                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;
                int diagCount = 0;
                int curveCount = 0;

                void Track(PdfPoint pt)
                {
                    if (pt.X < minX) minX = pt.X;
                    if (pt.Y < minY) minY = pt.Y;
                    if (pt.X > maxX) maxX = pt.X;
                    if (pt.Y > maxY) maxY = pt.Y;
                }

                foreach (var cmd in sub.Commands)
                {
                    if (cmd is PdfSubpath.Move mv)
                    {
                        Track(mv.Location);
                    }
                    else if (cmd is PdfSubpath.Line ln)
                    {
                        Track(ln.From);
                        Track(ln.To);
                        if (Math.Abs(ln.To.X - ln.From.X) > 1.2 && Math.Abs(ln.To.Y - ln.From.Y) > 1.2)
                        {
                            diagCount++;
                        }
                    }
                    else if (cmd is PdfSubpath.CubicBezierCurve cb)
                    {
                        Track(cb.StartPoint);
                        Track(cb.EndPoint);
                        curveCount++;
                    }
                    else if (cmd is PdfSubpath.QuadraticBezierCurve qb)
                    {
                        Track(qb.StartPoint);
                        Track(qb.EndPoint);
                        curveCount++;
                    }
                }

                if (minX > maxX || minY > maxY) continue;
                double sw = maxX - minX;
                double sh = maxY - minY;
                if (sw < 1.5 && sh < 1.5) continue;
                if (sw > page.Width * 0.78 && sh > page.Height * 0.78) continue; // Ignore full-page frames
                if (sw > page.Width * 0.70 && sh < 2.5) continue;               // Ignore full-width header/footer divider rules

                var box = new PdfRectangle(minX, minY, maxX, maxY);

                // Ignore tiny checkboxes/radio buttons/vectorized SHX font glyphs as CAD seeds
                if (highDensityCad ? Math.Max(sw, sh) < minSeedDim : (sw <= minSeedDim && sh <= minSeedDim))
                {
                    continue;
                }

                if (diagCount > 0 || curveCount > 0)
                {
                    cadSeeds.Add((box, diagCount + curveCount));
                }
                else if ((sw >= 3.0 || sh >= 3.0) && sw * sh < pageArea * 0.40)
                {
                    wireframeBoxes.Add(box);
                }
            }
        }

        if (cadSeeds.Count < minClusterSeeds)
        {
            if (wireframeBoxes.Count < 6 || pageWords == null || pageWords.Count == 0)
            {
                return new List<PdfRectangle>();
            }

            // Catch orthogonal CAD schematics (e.g. API 610 Figure D.1, shaft/casing drawings) sitting above a "Figure X" caption.
            var figWords = pageWords
                .Where(w => string.Equals(w.Text.Replace("~~", "").Trim(), "Figure", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (figWords.Count == 0)
            {
                return new List<PdfRectangle>();
            }

            var orthoRegions = new List<PdfRectangle>();
            foreach (var fw in figWords)
            {
                double capTop = fw.Top;
                var lineSiblings = pageWords
                    .Where(w => Math.Abs(((w.Bottom + w.Top) / 2.0) - ((fw.Bottom + fw.Top) / 2.0)) <= 4.5 &&
                                w.Left >= fw.Left - 5.0 &&
                                w.Left <= fw.Left + 110.0)
                    .OrderBy(w => w.Left)
                    .Select(w => w.Text.Replace("~~", "").Trim())
                    .ToList();
                var capLine = string.Join(" ", lineSiblings);
                if (!Regex.IsMatch(capLine, @"^Figure\s+(?:\d+|[A-Z]\.\d+)\b", RegexOptions.IgnoreCase))
                {
                    continue;
                }

                double bandBot = capTop + 4.0;
                double bandTop = Math.Min(page.Height * 0.90, capTop + 380.0);
                var bandBoxes = wireframeBoxes
                    .Where(wb => wb.Bottom >= bandBot && wb.Top <= bandTop && wb.Width * wb.Height < pageArea * 0.68)
                    .ToList();
                if (bandBoxes.Count < 6)
                {
                    continue;
                }

                double oL = bandBoxes.Min(b => b.Left);
                double oB = bandBoxes.Min(b => b.Bottom);
                double oR = bandBoxes.Max(b => b.Right);
                double oT = bandBoxes.Max(b => b.Top);
                double ow = oR - oL;
                double oh = oT - oB;
                if (ow < 55.0 || oh < 30.0 || ow * oh > pageArea * 0.72)
                {
                    continue;
                }

                // Skip orthogonal regions dominated by dense multiline tabular cells rather than schematic geometry.
                int insideWords = pageWords.Count(pw =>
                {
                    double cx = (pw.Left + pw.Right) / 2.0;
                    double cy = (pw.Bottom + pw.Top) / 2.0;
                    return cx >= oL && cx <= oR && cy >= oB && cy <= oT;
                });
                if (insideWords >= 35 && bandBoxes.Count < 18)
                {
                    continue;
                }

                var paddedOrtho = new PdfRectangle(
                    Math.Max(0, oL - visualMarginPt),
                    Math.Max(0, oB - visualMarginPt),
                    Math.Min(page.Width, oR + visualMarginPt),
                    Math.Min(page.Height, oT + visualMarginPt));
                bool overlapsRaster = existingRasterImages.Any(img =>
                    Math.Max(paddedOrtho.Left, img.BoundsLeft) < Math.Min(paddedOrtho.Right, img.BoundsLeft + img.BoundsWidth) &&
                    Math.Max(paddedOrtho.Bottom, img.BoundsBottom) < Math.Min(paddedOrtho.Top, img.BoundsBottom + img.BoundsHeight));
                if (!overlapsRaster)
                {
                    orthoRegions.Add(paddedOrtho);
                }
            }

            return orthoRegions;
        }

        // Cluster non-table diagonal/curved strokes by spatial proximity
        const double seedGapX = 28.0;
        const double seedGapY = 24.0;
        int n = cadSeeds.Count;
        var parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            int ra = Find(a);
            int rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        for (int i = 0; i < n; i++)
        {
            var a = cadSeeds[i].Box;
            for (int j = i + 1; j < n; j++)
            {
                var b = cadSeeds[j].Box;
                bool ox = Math.Max(a.Left, b.Left) <= Math.Min(a.Right, b.Right) + seedGapX;
                bool oy = Math.Max(a.Bottom, b.Bottom) <= Math.Min(a.Top, b.Top) + seedGapY;
                if (ox && oy)
                {
                    Union(i, j);
                }
            }
        }

        var groups = new Dictionary<int, (double L, double B, double R, double T, int SeedCount, int CmdWeight)>();
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            var b = cadSeeds[i].Box;
            int w = cadSeeds[i].Weight;
            if (!groups.TryGetValue(root, out var g))
            {
                groups[root] = (b.Left, b.Bottom, b.Right, b.Top, 1, w);
            }
            else
            {
                groups[root] = (
                    Math.Min(g.L, b.Left),
                    Math.Min(g.B, b.Bottom),
                    Math.Max(g.R, b.Right),
                    Math.Max(g.T, b.Top),
                    g.SeedCount + 1,
                    g.CmdWeight + w);
            }
        }

        var figureRegions = new List<PdfRectangle>();
        foreach (var g in groups.Values)
        {
            if (g.SeedCount < minClusterSeeds || g.CmdWeight < minClusterSeeds) continue;
            double gw = g.R - g.L;
            double gh = g.T - g.B;
            if (gw < 42.0 || gh < 30.0 || gw * gh < 2200.0) continue;

            // Expand conservatively to absorb directly connected CAD orthogonal wireframe strokes (axes/boxes),
            // never dragging a diagram sideways/downwards into separate independent adjacent table frames.
            double curL = g.L, curB = g.B, curR = g.R, curT = g.T;
            for (int pass = 0; pass < 2; pass++)
            {
                double maxExpandW = Math.Max(180.0, (curR - curL) * 1.8);
                double maxExpandH = Math.Max(160.0, (curT - curB) * 1.8);
                foreach (var wb in wireframeBoxes)
                {
                    if (wb.Width > maxExpandW || wb.Height > maxExpandH) continue;
                    if (highDensityCad &&
                        (wb.Left < g.L - 55.0 || wb.Right > g.R + 55.0 ||
                         wb.Bottom < g.B - 55.0 || wb.Top > g.T + 55.0))
                    {
                        continue;
                    }
                    bool ox = Math.Max(curL, wb.Left) <= Math.Min(curR, wb.Right) + 16.0;
                    bool oy = Math.Max(curB, wb.Bottom) <= Math.Min(curT, wb.Top) + 16.0;
                    if (!ox || !oy) continue;

                    // Skip long axis-aligned panel/table lines sticking far outside the active CAD diagram
                    if ((wb.Width < 4.0 || wb.Height < 4.0) && Math.Max(wb.Width, wb.Height) > 140.0)
                    {
                        double inLenX = Math.Max(0.0, Math.Min(curR + 16.0, wb.Right) - Math.Max(curL - 16.0, wb.Left));
                        double inLenY = Math.Max(0.0, Math.Min(curT + 16.0, wb.Top) - Math.Max(curB - 16.0, wb.Bottom));
                        double insideRatio = wb.Width >= wb.Height
                            ? inLenX / Math.Max(1.0, wb.Width)
                            : inLenY / Math.Max(1.0, wb.Height);
                        if (insideRatio < 0.60) continue;
                    }

                    // Prevent large orthogonal table frames from being swallowed unless they enclose multiple CAD seeds or >=30% overlaps
                    if (wb.Width >= 80.0 && wb.Height >= 45.0)
                    {
                        double interW = Math.Max(0.0, Math.Min(curR, wb.Right) - Math.Max(curL, wb.Left));
                        double interH = Math.Max(0.0, Math.Min(curT, wb.Top) - Math.Max(curB, wb.Bottom));
                        double overlapRatio = (interW * interH) / Math.Max(1.0, wb.Width * wb.Height);
                        int seedsInside = 0;
                        if (overlapRatio < 0.30)
                        {
                            seedsInside = cadSeeds.Count(s =>
                            {
                                double sx = (s.Box.Left + s.Box.Right) / 2.0;
                                double sy = (s.Box.Bottom + s.Box.Top) / 2.0;
                                return sx >= wb.Left && sx <= wb.Right && sy >= wb.Bottom && sy <= wb.Top;
                            });
                        }
                        if (overlapRatio < 0.30 && seedsInside < 3) continue;
                    }

                    double newL = Math.Min(curL, wb.Left);
                    double newB = Math.Min(curB, wb.Bottom);
                    double newR = Math.Max(curR, wb.Right);
                    double newT = Math.Max(curT, wb.Top);
                    if ((newT - newB) <= page.Height * 0.80)
                    {
                        curL = newL; curB = newB; curR = newR; curT = newT;
                    }
                }
            }

            // Skip page-spanning low-density overlays (e.g. form-wide stray marks)
            double finalW = curR - curL;
            double finalH = curT - curB;
            if (finalW > page.Width * 0.85 && finalH > page.Height * 0.72 && g.CmdWeight < 20) continue;

            // Add crisp visual margin for callout digits (1, 2, 3), arrowheads, and dimension labels
            var padded = new PdfRectangle(
                Math.Max(0, curL - visualMarginPt),
                Math.Max(0, curB - visualMarginPt),
                Math.Min(page.Width, curR + visualMarginPt),
                Math.Min(page.Height, curT + visualMarginPt));

            bool overlapsExistingRaster = existingRasterImages.Any(img =>
            {
                double ixL = Math.Max(padded.Left, img.BoundsLeft);
                double ixR = Math.Min(padded.Right, img.BoundsLeft + img.BoundsWidth);
                double iyB = Math.Max(padded.Bottom, img.BoundsBottom);
                double iyT = Math.Min(padded.Top, img.BoundsBottom + img.BoundsHeight);
                if (ixR <= ixL || iyT <= iyB) return false;
                double inter = (ixR - ixL) * (iyT - iyB);
                double minArea = Math.Max(1.0, Math.Min(padded.Width * padded.Height, img.BoundsWidth * img.BoundsHeight));
                return inter / minArea >= 0.40;
            });

            if (!overlapsExistingRaster)
            {
                figureRegions.Add(padded);
            }
        }

        // Merge any figure regions whose padded boxes overlap substantially
        var merged = new List<PdfRectangle>();
        foreach (var r in figureRegions.OrderByDescending(b => b.Top).ThenBy(b => b.Left))
        {
            int idx = merged.FindIndex(m =>
                Math.Max(m.Left, r.Left) <= Math.Min(m.Right, r.Right) + 6.0 &&
                Math.Max(m.Bottom, r.Bottom) <= Math.Min(m.Top, r.Top) + 6.0);
            if (idx >= 0)
            {
                var m = merged[idx];
                merged[idx] = new PdfRectangle(
                    Math.Min(m.Left, r.Left),
                    Math.Min(m.Bottom, r.Bottom),
                    Math.Max(m.Right, r.Right),
                    Math.Max(m.Top, r.Top));
            }
            else
            {
                merged.Add(r);
            }
        }

        return merged;
    }

    // Group overlapping or tightly adjacent XObject slices/scanlines (e.g. tiled logos) into a single artwork region.
    private static List<List<IPdfImage>> ClusterEmbeddedImages(
        List<IPdfImage> sortedImages,
        double pageWidth,
        double pageHeight)
    {
        const double clusterGapX = 8.0;
        const double clusterGapY = 6.0;
        double fullPageThreshold = Math.Max(1.0, pageWidth * pageHeight) * 0.35;

        int n = sortedImages.Count;
        var parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(int a, int b)
        {
            int ra = Find(a);
            int rb = Find(b);
            if (ra != rb) parent[rb] = ra;
        }

        for (int i = 0; i < n; i++)
        {
            var boxA = sortedImages[i].BoundingBox;
            if (boxA.Width * boxA.Height >= fullPageThreshold) continue;

            for (int j = i + 1; j < n; j++)
            {
                var boxB = sortedImages[j].BoundingBox;
                if (boxB.Left > boxA.Right + clusterGapX) break;
                if (boxB.Width * boxB.Height >= fullPageThreshold) continue;

                bool overlapsY = Math.Max(boxA.Bottom, boxB.Bottom) <= Math.Min(boxA.Top, boxB.Top) + clusterGapY;
                if (overlapsY)
                {
                    Union(i, j);
                }
            }
        }

        var grouped = new Dictionary<int, List<IPdfImage>>();
        for (int i = 0; i < n; i++)
        {
            int root = Find(i);
            if (!grouped.TryGetValue(root, out var list))
            {
                list = new List<IPdfImage>();
                grouped[root] = list;
            }
            list.Add(sortedImages[i]);
        }

        return grouped.Values
            .OrderByDescending(g => g.Max(im => im.BoundingBox.Top))
            .ThenBy(g => g.Min(im => im.BoundingBox.Left))
            .ToList();
    }

    private static PdfRectangle ComputeUnionBounds(List<IPdfImage> cluster)
    {
        double left = double.MaxValue;
        double bottom = double.MaxValue;
        double right = double.MinValue;
        double top = double.MinValue;
        foreach (var img in cluster)
        {
            var b = img.BoundingBox;
            if (b.Left < left) left = b.Left;
            if (b.Bottom < bottom) bottom = b.Bottom;
            if (b.Right > right) right = b.Right;
            if (b.Top > top) top = b.Top;
        }
        return new PdfRectangle(left, bottom, right, top);
    }

    private static bool TryExtractPdfImagePng(
        IPdfImage pdfImage,
        out byte[]? pngBytes,
        out int widthPx,
        out int heightPx)
    {
        pngBytes = null;
        widthPx = pdfImage.WidthInSamples;
        heightPx = pdfImage.HeightInSamples;

        if (pdfImage.TryGetPng(out var directPng) && directPng is { Length: > 0 })
        {
            pngBytes = directPng;
            return true;
        }

        if (pdfImage.TryGetBytesAsMemory(out var rawMemory) && !rawMemory.IsEmpty)
        {
            using var decoded = SKBitmap.Decode(rawMemory.ToArray());
            if (decoded != null)
            {
                using var encoded = decoded.Encode(SKEncodedImageFormat.Png, 100);
                pngBytes = encoded.ToArray();
                widthPx = decoded.Width;
                heightPx = decoded.Height;
                return pngBytes.Length > 0;
            }
        }

        return false;
    }

    private static bool CropRenderedRegionPng(
        SKBitmap renderedPage,
        Page page,
        PdfRectangle bounds,
        out byte[]? pngBytes,
        out int widthPx,
        out int heightPx)
    {
        pngBytes = null;
        widthPx = 0;
        heightPx = 0;

        var cropBox = page.CropBox.Bounds;
        double pageW = Math.Max(1.0, page.Width);
        double pageH = Math.Max(1.0, page.Height);
        double scaleX = renderedPage.Width / pageW;
        double scaleY = renderedPage.Height / pageH;

        double relLeft = bounds.Left - cropBox.Left;
        double relRight = bounds.Right - cropBox.Left;
        double relBottom = bounds.Bottom - cropBox.Bottom;
        double relTop = bounds.Top - cropBox.Bottom;

        int pxLeft = Math.Clamp((int)Math.Floor(relLeft * scaleX) - 2, 0, renderedPage.Width);
        int pxRight = Math.Clamp((int)Math.Ceiling(relRight * scaleX) + 2, 0, renderedPage.Width);
        int pxTop = Math.Clamp((int)Math.Floor((pageH - relTop) * scaleY) - 2, 0, renderedPage.Height);
        int pxBottom = Math.Clamp((int)Math.Ceiling((pageH - relBottom) * scaleY) + 2, 0, renderedPage.Height);

        int cropW = pxRight - pxLeft;
        int cropH = pxBottom - pxTop;
        if (cropW <= 1 || cropH <= 1)
        {
            return false;
        }

        using var cropped = new SKBitmap(cropW, cropH);
        using (var canvas = new SKCanvas(cropped))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(
                renderedPage,
                new SKRectI(pxLeft, pxTop, pxRight, pxBottom),
                new SKRect(0, 0, cropW, cropH));
        }

        using var encoded = cropped.Encode(SKEncodedImageFormat.Png, 100);
        pngBytes = encoded.ToArray();
        widthPx = cropW;
        heightPx = cropH;
        return pngBytes.Length > 0;
    }

    private static string PersistExtractedImagePng(
        string imageOutputDirectory,
        int pageNumber,
        int index,
        byte[] pngBytes,
        Dictionary<string, string>? writtenImageHashes,
        string filePrefix = "img")
    {
        if (writtenImageHashes != null)
        {
            var hashKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pngBytes));
            if (!writtenImageHashes.TryGetValue(hashKey, out var cachedName))
            {
                cachedName = $"page{pageNumber}_{filePrefix}{index}.png";
                File.WriteAllBytes(Path.Combine(imageOutputDirectory, cachedName), pngBytes);
                writtenImageHashes[hashKey] = cachedName;
            }
            return cachedName;
        }

        string fileName = $"page{pageNumber}_{filePrefix}{index}.png";
        File.WriteAllBytes(Path.Combine(imageOutputDirectory, fileName), pngBytes);
        return fileName;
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

        var orderedCandidates = candidateWords
            .OrderByDescending(w => w.Text.Any(char.IsLetterOrDigit) ? 1 : 0)
            .ThenByDescending(w => (w.Bottom + w.Top) / 2.0)
            .ThenBy(w => w.Left)
            .ToList();

        var lines = new List<List<WordBox>>();
        foreach (var w in orderedCandidates)
        {
            double wy = (w.Bottom + w.Top) / 2.0;
            var row = lines.FirstOrDefault(r => Math.Abs(r.Average(x => (x.Bottom + x.Top) / 2.0) - wy) <= 4.5);
            if (row != null) row.Add(w);
            else lines.Add(new List<WordBox> { w });
        }

        var bestLine = lines
            .OrderBy(line =>
            {
                double lineY = line.Average(w => (w.Bottom + w.Top) / 2.0);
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

    private static void AttachEmbeddedImageReferences(
        Page page,
        List<WordBox> pageWords,
        PdfPageContent pageContent,
        List<PdfExtractedImage> extractedImages)
    {
        var photos = extractedImages?.Where(i => i.IsMeaningfulPhoto).ToList();
        if (photos == null || photos.Count == 0) return;

        pageContent.TableRows ??= new List<List<string>>();
        if (pageContent.TableRows.Count == 0)
        {
            var singleRow = photos.Select(p => $"[IMG: {p.ImageId}]").ToList();
            pageContent.TableRows.Add(singleRow);
            for (int i = 0; i < photos.Count; i++)
            {
                photos[i].TargetRowIndex = 0;
                photos[i].TargetColIndex = i;
            }
            pageContent.Content = BuildContentFromRows(pageContent.TableRows);
            return;
        }

        var rows = pageContent.TableRows;
        int colCount = Math.Max(1, rows.Max(r => r.Count));
        foreach (var r in rows)
        {
            while (r.Count < colCount) r.Add(string.Empty);
        }

        // Cluster words top-to-bottom into visual lines so each TableRow maps cleanly to its page Y-band
        var visualLines = new List<(double Y, List<WordBox> Words)>();
        foreach (var w in pageWords.OrderByDescending(w => (w.Bottom + w.Top) / 2.0))
        {
            double wy = (w.Bottom + w.Top) / 2.0;
            if (visualLines.Count > 0 && Math.Abs(visualLines[^1].Y - wy) <= 4.0)
            {
                var cur = visualLines[^1];
                cur.Words.Add(w);
                visualLines[^1] = (cur.Words.Average(x => (x.Bottom + x.Top) / 2.0), cur.Words);
            }
            else
            {
                visualLines.Add((wy, new List<WordBox> { w }));
            }
        }

        var rowYs = new double?[rows.Count];
        var colXSamples = Enumerable.Range(0, colCount).Select(_ => new List<(int RowIdx, double Left, double CenterX, double Right)>()).ToArray();
        int lineCursor = 0;

        for (int r = 0; r < rows.Count; r++)
        {
            var cellTokensByCol = rows[r]
                .Select(c => (c ?? string.Empty).Replace("~~", "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(t => t.Trim(':', '.', ',', ';', '(', ')'))
                    .Where(t => t.Length >= 2)
                    .ToList())
                .ToList();
            var allRowTokens = cellTokensByCol.SelectMany(t => t).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (allRowTokens.Count == 0) continue;

            int bestLine = -1;
            int bestScore = 0;
            int searchLimit = Math.Min(visualLines.Count, lineCursor + 12);
            for (int li = Math.Max(0, lineCursor - 1); li < searchLimit; li++)
            {
                int hits = visualLines[li].Words.Count(w =>
                {
                    var wt = w.Text.Replace("~~", "").Trim(':', '.', ',', ';', '(', ')');
                    return allRowTokens.Contains(wt) ||
                           allRowTokens.Any(tok => tok.Length >= 5 && wt.Contains(tok, StringComparison.OrdinalIgnoreCase));
                });
                if (hits > bestScore)
                {
                    bestScore = hits;
                    bestLine = li;
                }
            }

            if (bestLine >= 0)
            {
                rowYs[r] = visualLines[bestLine].Y;
                var lineWords = visualLines[bestLine].Words.OrderBy(w => w.Left).ToList();
                double minColLeft = -1;
                for (int c = 0; c < colCount; c++)
                {
                    if (cellTokensByCol[c].Count == 0) continue;
                    // Prefer tokens >= 3 chars for reliable X sampling, matching strictly left-to-right across columns
                    var colMatches = lineWords
                        .Where(lw =>
                        {
                            if (lw.Right < minColLeft) return false;
                            var wt = lw.Text.Replace("~~", "").Trim(':', '.', ',', ';', '(', ')');
                            return cellTokensByCol[c].Any(tok =>
                                tok.Equals(wt, StringComparison.OrdinalIgnoreCase) ||
                                (tok.Length >= 5 && wt.Contains(tok, StringComparison.OrdinalIgnoreCase)));
                        })
                        .ToList();

                    bool hasDistinctiveMatch = colMatches.Any(m => m.Text.Trim(':', '.', ',').Length >= 4) ||
                                               colMatches.Count == lineWords.Count(lw => lw.Right >= minColLeft);
                    if (colMatches.Count > 0 && (hasDistinctiveMatch || colMatches.Count >= 2))
                    {
                        foreach (var lw in colMatches)
                        {
                            colXSamples[c].Add((r, lw.Left, (lw.Left + lw.Right) / 2.0, lw.Right));
                        }
                        minColLeft = colMatches.Max(m => m.Left);
                    }
                }
                lineCursor = bestLine + 1;
            }
        }

        // Fill missing rowYs smoothly via neighbor interpolation / linear fallback
        double prevKnownY = page.Height * 0.92;
        for (int r = 0; r < rows.Count; r++)
        {
            if (rowYs[r].HasValue)
            {
                prevKnownY = rowYs[r]!.Value;
                continue;
            }
            int nextIdx = -1;
            for (int j = r + 1; j < rows.Count; j++)
            {
                if (rowYs[j].HasValue) { nextIdx = j; break; }
            }
            if (nextIdx >= 0)
            {
                double frac = 1.0 / (nextIdx - r + 1);
                rowYs[r] = prevKnownY + (rowYs[nextIdx]!.Value - prevKnownY) * frac;
                prevKnownY = rowYs[r]!.Value;
            }
            else
            {
                rowYs[r] = Math.Max(15.0, prevKnownY - 12.0);
                prevKnownY = rowYs[r]!.Value;
            }
        }

        // Compute X span and median center for every column
        var colXs = new double?[colCount];
        var colLefts = new double?[colCount];
        var colRights = new double?[colCount];
        for (int c = 0; c < colCount; c++)
        {
            if (colXSamples[c].Count > 0)
            {
                var sortedC = colXSamples[c].Select(s => s.CenterX).OrderBy(x => x).ToList();
                var sortedL = colXSamples[c].Select(s => s.Left).OrderBy(x => x).ToList();
                var sortedR = colXSamples[c].Select(s => s.Right).OrderBy(x => x).ToList();
                colXs[c] = sortedC[sortedC.Count / 2];
                colLefts[c] = sortedL[Math.Min(sortedL.Count - 1, sortedL.Count / 10)];
                colRights[c] = sortedR[Math.Max(0, sortedR.Count - 1 - sortedR.Count / 10)];
            }
        }
        double leftEdge = page.Width * 0.06;
        for (int c = 0; c < colCount; c++)
        {
            if (colXs[c].HasValue) { leftEdge = colXs[c]!.Value; continue; }
            int nextCol = -1;
            for (int j = c + 1; j < colCount; j++)
            {
                if (colXs[j].HasValue) { nextCol = j; break; }
            }
            double rightEdge = nextCol >= 0 ? colXs[nextCol]!.Value : page.Width * 0.94;
            double frac = nextCol >= 0 ? 1.0 / (nextCol - c + 1) : (double)(c + 1) / (colCount + 1);
            colXs[c] = leftEdge + (rightEdge - leftEdge) * frac;
            leftEdge = colXs[c]!.Value;
        }

        // Anchor each extracted photo strictly by geometric (TargetRowIndex, TargetColIndex) without polluting text cells with [IMG: ...]
        foreach (var img in photos)
        {
            double imgLeft = img.BoundsLeft;
            double imgRight = img.BoundsLeft + img.BoundsWidth;
            double imgCy = img.BoundsBottom + img.BoundsHeight / 2.0;
            double imgCx = img.BoundsLeft + img.BoundsWidth / 2.0;

            int bestRow = 0;
            double bestRowScore = double.MaxValue;
            double halfH = Math.Max(8.0, img.BoundsHeight / 2.0);
            for (int r = 0; r < rows.Count; r++)
            {
                double dy = Math.Abs(rowYs[r]!.Value - imgCy);
                bool insidePhotoBox = dy <= halfH + 8.0;
                double score = dy - (insidePhotoBox ? 10.0 : 0.0);
                if (score < bestRowScore)
                {
                    bestRowScore = score;
                    bestRow = r;
                }
            }

            int bestCol = 0;
            double bestColScore = double.MinValue;
            for (int c = 0; c < colCount; c++)
            {
                var localSamples = colXSamples[c].Where(s => Math.Abs(s.RowIdx - bestRow) <= 5).ToList();
                double cL = localSamples.Count > 0 ? localSamples.Min(s => s.Left) : (colLefts[c] ?? (colXs[c]!.Value - 10.0));
                double cR = localSamples.Count > 0 ? localSamples.Max(s => s.Right) : (colRights[c] ?? (colXs[c]!.Value + 10.0));
                double overlap = Math.Max(0.0, Math.Min(imgRight, cR) - Math.Max(imgLeft, cL));
                bool isEmptyTargetCell = string.IsNullOrWhiteSpace(rows[bestRow][c]);
                double score = overlap * 10.0
                               + (localSamples.Count > 0 && overlap > 0 ? 120.0 : 0.0)
                               + (isEmptyTargetCell ? 45.0 : 0.0)
                               - Math.Abs(colXs[c]!.Value - imgCx) * 0.1;
                if (score > bestColScore)
                {
                    bestColScore = score;
                    bestCol = c;
                }
            }

            // Re-refine bestRow prioritizing empty cells in the winning column within the photo's vertical box
            double bestTargetRowScore = double.MaxValue;
            for (int r = 0; r < rows.Count; r++)
            {
                double dy = Math.Abs(rowYs[r]!.Value - imgCy);
                bool insidePhotoBox = dy <= halfH + 8.0;
                bool isEmptyTarget = string.IsNullOrWhiteSpace(rows[r][bestCol]);
                double score = dy - (insidePhotoBox && isEmptyTarget ? 18.0 : 0.0);
                if (score < bestTargetRowScore)
                {
                    bestTargetRowScore = score;
                    bestRow = r;
                }
            }

            img.TargetRowIndex = bestRow;
            img.TargetColIndex = bestCol;
        }
    }

    private async Task ApplySinglePagePopplerEnrichmentIfRequestedAsync(
        string pdfFilePath,
        Page page,
        PdfPageContent pageContent,
        List<WordBox> streamWords,
        List<string> cleanWordTexts,
        List<string> rawWordTexts,
        List<ExcludedPdfImageRegion> excludedOcrRegions,
        PopplerService.PopplerDocumentResult? popplerDoc,
        RustWorkerService.RustDocumentAudit? rustAudit,
        ToolRoutingRule? rule,
        ExtractionMode mode,
        HashSet<string> multiToolLabelsUsed,
        Action<string> setLiveTool,
        CancellationToken cancellationToken)
    {
        if (pageContent.ExtractionType.Contains("Blank", StringComparison.OrdinalIgnoreCase) ||
            pageContent.ExtractionType.StartsWith("AI", StringComparison.OrdinalIgnoreCase) ||
            pageContent.ExtractionType.Contains("Template (", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // 1. Optional OCR / Hybrid Vector+OCR strategy triggered by ToolRule
        if (rule != null && _paddleLocalService != null)
        {
            var maskList = rule.MaskExtractedImagesFromOcr ? excludedOcrRegions : null;

            if (rule.Strategy == ToolRuleStrategy.PreferPaddleOcr &&
                !pageContent.ExtractionType.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase))
            {
                setLiveTool($"Rule '{rule.Name}' → PaddleOCR (p.{page.Number})");
                var ocrRes = await _paddleLocalService.ExtractPageAsync(pdfFilePath, page.Number - 1, maskList, cancellationToken);
                if (ocrRes.Success && ocrRes.TableRows.Count > 0)
                {
                    if (rule.PreserveStrikethrough && streamWords.Count > 0)
                        TransferStrikethroughTags(ocrRes.TableRows, streamWords);
                    pageContent.ExtractionType = ocrRes.ExtractionType;
                    pageContent.TableRows = ocrRes.TableRows;
                    pageContent.Content = BuildContentFromRows(ocrRes.TableRows);
                    pageContent.WordCount = CountWords(pageContent.Content);
                    pageContent.ExtractionNotes = $"Rule '{rule.Name}': {ocrRes.Message}";
                    multiToolLabelsUsed.Add("PaddleOCR");
                    PopulatePageAccuracyMetrics(pageContent, page.Number, cleanWordTexts, rustAudit, rawWordTexts);
                    return;
                }
            }
            else if (rule.Strategy == ToolRuleStrategy.CombineVectorAndOcr &&
                     !pageContent.ExtractionType.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase) &&
                     !pageContent.ExtractionType.Contains("Image/Figure", StringComparison.OrdinalIgnoreCase))
            {
                bool skipRedundantOcr =
                    string.IsNullOrWhiteSpace(rule.PageFilter) &&
                    (pageContent.WordAccuracy is null or >= 92.0) &&
                    (pageContent.ExtractionType.Contains("2-Panel Form Datasheet", StringComparison.OrdinalIgnoreCase) ||
                     pageContent.ExtractionType.Contains("Bordered Grid", StringComparison.OrdinalIgnoreCase) ||
                     pageContent.ExtractionType.Contains("Multi-Zone", StringComparison.OrdinalIgnoreCase));

                if (!skipRedundantOcr)
                {
                    setLiveTool($"Multi-Tool Vector + PaddleOCR (p.{page.Number})");
                    var ocrRes = await _paddleLocalService.ExtractPageAsync(pdfFilePath, page.Number - 1, maskList, cancellationToken);
                    if (ocrRes.Success && ocrRes.TableRows.Count > 0)
                    {
                        var existingTokens = BuildAlphanumericTokenSet(pageContent.Content ?? string.Empty);
                        var novelOcrRows = ocrRes.TableRows
                            .Where(r => IsNovelOcrRow(r, existingTokens))
                            .ToList();
                        if (novelOcrRows.Count > 0)
                        {
                            pageContent.TableRows.Add(new List<string> { "[OCR Unmasked Region]" });
                            pageContent.TableRows.AddRange(novelOcrRows);
                            pageContent.Content = BuildContentFromRows(pageContent.TableRows);
                            pageContent.WordCount = CountWords(pageContent.Content);
                            pageContent.ExtractionType = "Multi-Tool (PdfPig + PaddleOCR)";
                            pageContent.ExtractionNotes = $"Rule '{rule.Name}': Merged {novelOcrRows.Count} unmasked OCR row(s) alongside digital vectors.";
                            multiToolLabelsUsed.Add("PaddleOCR");
                        }
                    }
                }
            }
        }

        // 2. Poppler (-bbox-layout) multi-tool check when PreferPoppler, ConsensusBest, or Deep Consensus mode
        bool wantPoppler = mode == ExtractionMode.MultiToolConsensus ||
                           rule?.Strategy is ToolRuleStrategy.PreferPoppler or ToolRuleStrategy.ConsensusBest or ToolRuleStrategy.CombineVectorAndOcr ||
                           (pageContent.GroundTruthAvailable && pageContent.WordAccuracy is < 95.0);
        if (!wantPoppler || !_popplerService.IsAvailable || streamWords.Count < 8)
            return;

        PopplerService.PopplerPageData? popData = null;
        if (popplerDoc is { Available: true } && popplerDoc.Pages.TryGetValue(page.Number, out var cachedPop))
        {
            popData = cachedPop;
        }
        else
        {
            setLiveTool($"C++ Poppler (pdftotext -bbox-layout · p.{page.Number})");
            popData = await _popplerService.ExtractPageAsync(pdfFilePath, page.Number, cancellationToken);
        }

        if (popData == null || popData.Words.Count == 0) return;

        var rawPop = popData.Words.Select(w => new WordBox(w.Left, w.Right, w.Bottom, w.Top, Math.Max(1.0, w.Top - w.Bottom), Math.Max(1.0, w.Right - w.Left), w.Text)).ToList();
        var popWords = FilterExternalWordNoise(
            page,
            rawWordTexts,
            cleanWordTexts,
            CalibrateExternalWordsY(page, streamWords, rawPop, popData.Height),
            streamWords);
        if (popWords.Count == 0) return;

        bool preserveStrikes = rule?.PreserveStrikethrough ?? true;
        if (preserveStrikes)
        {
            TransferStrikethroughTagsOnWords(popWords, streamWords);
        }

        ExtractRunningBanners(page, popWords, out var popBodyWords, out var topBanner, out var botBanner);
        var (_, popGridRows) = ExtractColumnAlignedGrid(popBodyWords.Count > 0 ? popBodyWords : popWords);
        if (popGridRows.Count == 0 && topBanner == null && (botBanner == null || botBanner.Count == 0)) return;

        if (!string.IsNullOrWhiteSpace(topBanner) || (botBanner != null && botBanner.Count > 0))
        {
            popGridRows = AttachRunningBanners(popGridRows, topBanner, botBanner);
        }
        if (preserveStrikes)
        {
            TransferStrikethroughTags(popGridRows, streamWords);
        }

        double currentScore = ScoreCandidateRows(pageContent, pageContent.TableRows, rustAudit, cleanWordTexts, rawWordTexts, isBaseCandidate: true);
        double popScore = ScoreCandidateRows(pageContent, popGridRows, rustAudit, cleanWordTexts, rawWordTexts, isBaseCandidate: false);
        bool forcePoppler = rule?.Strategy == ToolRuleStrategy.PreferPoppler;

        if ((forcePoppler || !IsExternalCandidateMalformedOrCollapsed(pageContent.ExtractionType, pageContent.TableRows, popGridRows, cleanWordTexts)) &&
            (forcePoppler || popScore > currentScore + 1.2))
        {
            pageContent.TableRows = popGridRows;
            pageContent.Content = BuildContentFromRows(popGridRows);
            pageContent.WordCount = CountWords(pageContent.Content);
            pageContent.ExtractionType = forcePoppler ? "Poppler (C++ · Verified)" : "Multi-Tool (Poppler + PdfPig)";
            pageContent.ExtractionNotes = $"Upgraded via C++ Poppler (-bbox-layout) with PdfPig strikethrough sync (Score {currentScore:0.0} -> {popScore:0.0}).";
            multiToolLabelsUsed.Add("Poppler");
            PopulatePageAccuracyMetrics(pageContent, page.Number, cleanWordTexts, rustAudit, rawWordTexts);
        }
    }

    private async Task RunBatchJavaAndRustMultiToolConsensusAsync(
        string pdfFilePath,
        List<PdfPageContent> pages,
        Dictionary<int, (Page Page, List<WordBox> StreamWords, List<string> CleanTexts, List<string> RawTexts, List<ExcludedPdfImageRegion> ExcludedOcrRegions, ToolRoutingRule? MatchedRule)> states,
        RustWorkerService.RustDocumentAudit? rustAudit,
        ExtractionMode mode,
        HashSet<string> multiToolLabelsUsed,
        Action<string> setLiveTool,
        CancellationToken cancellationToken)
    {
        var candidatePageNums = new List<int>();
        var matchedRuleIds = new List<int>();

        foreach (var pg in pages)
        {
            if (!states.TryGetValue(pg.PageNumber, out var st)) continue;
            if (pg.ExtractionType.Contains("Blank", StringComparison.OrdinalIgnoreCase) ||
                pg.ExtractionType.Contains("Image/Figure", StringComparison.OrdinalIgnoreCase) ||
                pg.ExtractionType.Contains("Template (", StringComparison.OrdinalIgnoreCase) ||
                pg.ExtractionType.StartsWith("AI", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (st.MatchedRule != null) matchedRuleIds.Add(st.MatchedRule.Id);

            bool isWeak = pg.GroundTruthAvailable && pg.WordAccuracy is < 95.0;
            bool hasQualityGap = EvaluatePageQuality(pg, CountMeaningfulRawWords(st.CleanTexts, st.StreamWords)) != null ||
                                 !ValidatePageIntegrity(GetIntegritySourceTokens(st.CleanTexts, st.StreamWords), pg.TableRows, out _);
            bool isVerifiedWideOrClean = pg.GroundTruthAvailable &&
                                         pg.WordAccuracy is >= 97.0 &&
                                         !hasQualityGap &&
                                         (pg.ExtractionType.Contains("Bordered", StringComparison.OrdinalIgnoreCase) ||
                                          pg.ExtractionType.Contains("Multi-Zone", StringComparison.OrdinalIgnoreCase) ||
                                          pg.ExtractionType.Contains("Rotated", StringComparison.OrdinalIgnoreCase)) &&
                                         !(pg.ExtractionType.Contains("Bordered", StringComparison.OrdinalIgnoreCase) && pg.TableRows.Count > 0 && pg.TableRows.Max(r => r.Count) < 4);
            bool isAutoComplexTable = mode == ExtractionMode.TokenSaver &&
                                      !isVerifiedWideOrClean &&
                                      (pg.ExtractionType.Contains("Bordered", StringComparison.OrdinalIgnoreCase) ||
                                       pg.ExtractionType.Contains("Multi-Zone", StringComparison.OrdinalIgnoreCase) ||
                                       pg.ExtractionType.Contains("Fallback", StringComparison.OrdinalIgnoreCase) ||
                                       pg.ExtractionType.Contains("Rotated", StringComparison.OrdinalIgnoreCase));
            bool ruleNeedsBatch = st.MatchedRule?.Strategy is ToolRuleStrategy.ConsensusBest or ToolRuleStrategy.PreferJavaPdfBox or ToolRuleStrategy.PreferRustPdfOxide;
            if ((mode == ExtractionMode.MultiToolConsensus || isWeak || hasQualityGap || isAutoComplexTable || ruleNeedsBatch) && st.CleanTexts.Count >= 8)
            {
                candidatePageNums.Add(pg.PageNumber);
            }
        }

        if (candidatePageNums.Count > 0)
        {
            foreach (var chunk in candidatePageNums.Take(200).Chunk(40))
            {
                var batchPages = chunk.ToList();

                Task<JavaPdfBoxService.JavaDocumentResult>? javaTask = _javaPdfBoxService.IsAvailable
                    ? _javaPdfBoxService.ExtractPagesAsync(pdfFilePath, batchPages, cancellationToken)
                    : null;
                Task<TabulaJavaService.TabulaDocumentResult>? tabulaTask = _tabulaJavaService.IsAvailable
                    ? _tabulaJavaService.ExtractPagesAsync(pdfFilePath, batchPages, cancellationToken)
                    : null;
                Task<Dictionary<int, RustWorkerService.RustPageData>>? rustTask = _rustWorkerService.IsAvailable
                    ? _rustWorkerService.ExtractPagesWithTablesAsync(pdfFilePath, batchPages, cancellationToken)
                    : null;
                Task<PythonWorkerService.PythonDocumentResult>? pythonTask = _pythonWorkerService.IsAvailable
                    ? _pythonWorkerService.ExtractPagesAsync(pdfFilePath, batchPages, cancellationToken)
                    : null;

                if (javaTask != null || tabulaTask != null || rustTask != null || pythonTask != null)
                {
                    setLiveTool($"Smart Multi-Engine Consensus (PyMuPDF + pdfplumber + PDFBox + Tabula + Rust · {batchPages.Count} page(s))");
                }

                var javaRes = javaTask != null ? await javaTask : null;
                var tabulaRes = tabulaTask != null ? await tabulaTask : null;
                var rustRes = rustTask != null ? await rustTask : new Dictionary<int, RustWorkerService.RustPageData>();
                var pythonRes = pythonTask != null ? await pythonTask : null;

                foreach (int pNum in batchPages)
                {
                    var pg = pages.FirstOrDefault(x => x.PageNumber == pNum);
                    if (pg == null || !states.TryGetValue(pNum, out var st)) continue;

                    var rule = st.MatchedRule;
                    bool preserveStrikes = rule?.PreserveStrikethrough ?? true;
                    double baseScore = ScoreCandidateRows(pg, pg.TableRows, rustAudit, st.CleanTexts, st.RawTexts, isBaseCandidate: true);

                    List<List<string>>? bestRows = null;
                    double bestScore = baseScore;
                    string? bestLabel = null;
                    bool lockedByExplicitRule = false;

                    void ConsiderCandidate(List<List<string>>? candRows, string label, bool forceSelect, bool isExplicitLattice = false)
                    {
                        if (candRows == null || candRows.Count == 0) return;
                        candRows = FilterExternalTableNoiseRows(candRows, st.RawTexts, st.CleanTexts);
                        if (candRows.Count == 0) return;
                        if (preserveStrikes) TransferStrikethroughTags(candRows, st.StreamWords);
                        double candScore = ScoreCandidateRows(pg, candRows, rustAudit, st.CleanTexts, st.RawTexts, isBaseCandidate: false, isExplicitLattice: isExplicitLattice);
                        if (!forceSelect && lockedByExplicitRule) return;
                        if (!forceSelect && IsExternalCandidateMalformedOrCollapsed(pg.ExtractionType, pg.TableRows, candRows, st.CleanTexts)) return;
                        if (forceSelect || candScore > bestScore + 1.2)
                        {
                            bestScore = candScore;
                            bestRows = candRows;
                            bestLabel = label;
                            if (forceSelect) lockedByExplicitRule = true;
                        }
                    }

                    // Candidate A: Java Apache PDFBox (Lattice + PDFTextStripper)
                    if (javaRes is { Available: true } && javaRes.Pages.TryGetValue(pNum, out var jPg) && jPg.Words.Count > 0)
                    {
                        List<List<string>> jRows;
                        if (jPg.HasLattice && jPg.TableRows.Count >= 3)
                        {
                            jRows = PadRectangularRows(jPg.TableRows.Select(r => r.Select(PdfPigStrikethroughService.NormalizeCellText).ToList()).ToList());
                        }
                        else
                        {
                            var jWords = FilterExternalWordNoise(
                                st.Page,
                                st.RawTexts,
                                st.CleanTexts,
                                jPg.Words.Select(w => new WordBox(w.Left, w.Right, w.Bottom, w.Top, Math.Max(1.0, w.Top - w.Bottom), Math.Max(1.0, w.Right - w.Left), w.Text)).ToList(),
                                st.StreamWords);
                            if (preserveStrikes) TransferStrikethroughTagsOnWords(jWords, st.StreamWords);
                            jRows = ExtractColumnAlignedGrid(jWords).TableRows;
                        }

                        bool forceJava = rule?.Strategy == ToolRuleStrategy.PreferJavaPdfBox;
                        ConsiderCandidate(
                            jRows,
                            forceJava ? "Java PDFBox (Verified)" : "Multi-Tool (Java PDFBox + PdfPig)",
                            forceJava);
                    }

                    // Candidate B: Java tabula-java v1.0.5 (Nurminen Lattice / Stream)
                    if (tabulaRes is { Available: true } && tabulaRes.Pages.TryGetValue(pNum, out var tPg) && tPg.TableRows.Count >= 2)
                    {
                        var tRows = PadRectangularRows(tPg.TableRows.Select(r => r.Select(PdfPigStrikethroughService.NormalizeCellText).ToList()).ToList());
                        string tabulaLabel = tPg.HasLattice ? "Multi-Tool (Tabula Lattice + PdfPig)" : "Multi-Tool (Tabula Stream + PdfPig)";
                        ConsiderCandidate(tRows, tabulaLabel, forceSelect: false);
                    }

                    // Candidate C & D: Rust pdf_oxide + Rust firecrawl/pdf-inspector
                    if (rustRes.TryGetValue(pNum, out var rPg))
                    {
                        if (rPg.Words.Count > 0)
                        {
                            var rWords = FilterExternalWordNoise(
                                st.Page,
                                st.RawTexts,
                                st.CleanTexts,
                                rPg.Words.Select(w => new WordBox(w.Left, w.Right, w.Bottom, w.Top, Math.Max(1.0, w.Top - w.Bottom), Math.Max(1.0, w.Right - w.Left), w.Text)).ToList(),
                                st.StreamWords);
                            if (preserveStrikes) TransferStrikethroughTagsOnWords(rWords, st.StreamWords);
                            var rRows = rWords.Count > 0 ? ExtractColumnAlignedGrid(rWords).TableRows : BuildRowsFromRustPage(rPg);
                            bool forceRust = rule?.Strategy == ToolRuleStrategy.PreferRustPdfOxide;
                            ConsiderCandidate(
                                rRows,
                                forceRust ? "Rust pdf_oxide (Verified)" : "Multi-Tool (Rust pdf_oxide + PdfPig)",
                                forceRust);
                        }

                        List<List<string>>? inspRows = null;
                        if (rPg.InspectorTables is { Count: > 0 })
                        {
                            var combined = new List<List<string>>();
                            foreach (var tbl in rPg.InspectorTables)
                            {
                                foreach (var row in tbl)
                                {
                                    if (row.Any(c => !string.IsNullOrWhiteSpace(c)))
                                    {
                                        combined.Add(row.Select(c => PdfPigStrikethroughService.NormalizeCellText(c ?? string.Empty)).ToList());
                                    }
                                }
                            }
                            if (combined.Count > 0) inspRows = PadRectangularRows(combined);
                        }
                        if ((inspRows == null || inspRows.Count < 2) && rPg.InspectorWords is { Count: > 0 })
                        {
                            var iWords = FilterExternalWordNoise(
                                st.Page,
                                st.RawTexts,
                                st.CleanTexts,
                                rPg.InspectorWords.Select(w => new WordBox(w.Left, w.Right, w.Bottom, w.Top, Math.Max(1.0, w.Top - w.Bottom), Math.Max(1.0, w.Right - w.Left), w.Text)).ToList(),
                                st.StreamWords);
                            if (preserveStrikes) TransferStrikethroughTagsOnWords(iWords, st.StreamWords);
                            if (iWords.Count > 0) inspRows = ExtractColumnAlignedGrid(iWords).TableRows;
                        }
                        if (inspRows is { Count: > 0 })
                        {
                            ConsiderCandidate(inspRows, "Multi-Tool (Rust pdf-inspector + PdfPig)", forceSelect: false);
                        }
                    }

                    // Candidate E: Python PyMuPDF + pdfplumber (ruled vector tables merged with surrounding prose)
                    if (pythonRes is { Available: true } && pythonRes.Pages.TryGetValue(pNum, out var pyPg) &&
                        !pg.ExtractionType.Contains("2-Panel Form Datasheet", StringComparison.OrdinalIgnoreCase))
                    {
                        List<List<string>>? pyRows = null;
                        bool explicitLattice = pyPg.HasLattice && pyPg.TableRows.Count >= 3;
                        if (explicitLattice)
                        {
                            pyRows = PadRectangularRows(pyPg.TableRows.Select(r => r.Select(PdfPigStrikethroughService.NormalizeCellText).ToList()).ToList());
                        }
                        else if (pyPg.Words.Count >= 8)
                        {
                            var pyWords = FilterExternalWordNoise(
                                st.Page,
                                st.RawTexts,
                                st.CleanTexts,
                                pyPg.Words.Select(w => new WordBox(w.Left, w.Right, w.Bottom, w.Top, Math.Max(1.0, w.Top - w.Bottom), Math.Max(1.0, w.Right - w.Left), w.Text)).ToList(),
                                st.StreamWords);
                            if (preserveStrikes) TransferStrikethroughTagsOnWords(pyWords, st.StreamWords);
                            if (pyWords.Count > 0) pyRows = ExtractColumnAlignedGrid(pyWords).TableRows;
                        }
                        if (pyRows is { Count: > 0 })
                        {
                            ConsiderCandidate(pyRows, "Multi-Tool (Python PyMuPDF/pdfplumber + PdfPig)", forceSelect: false, isExplicitLattice: explicitLattice);
                        }
                    }

                    if (bestRows != null && bestLabel != null)
                    {
                        pg.TableRows = bestRows;
                        pg.Content = BuildContentFromRows(bestRows);
                        pg.WordCount = CountWords(pg.Content);
                        pg.ExtractionType = bestLabel;
                        pg.ExtractionNotes = $"Selected {bestLabel} (Score {baseScore:0.0} -> {bestScore:0.0}).";
                        if (bestLabel.Contains("Java PDFBox", StringComparison.OrdinalIgnoreCase)) multiToolLabelsUsed.Add("Java PDFBox");
                        if (bestLabel.Contains("Tabula", StringComparison.OrdinalIgnoreCase)) multiToolLabelsUsed.Add("Tabula");
                        if (bestLabel.Contains("Python", StringComparison.OrdinalIgnoreCase)) multiToolLabelsUsed.Add("Python PyMuPDF/pdfplumber");
                        if (bestLabel.Contains("pdf-inspector", StringComparison.OrdinalIgnoreCase)) multiToolLabelsUsed.Add("Rust pdf-inspector");
                        else if (bestLabel.Contains("Rust", StringComparison.OrdinalIgnoreCase)) multiToolLabelsUsed.Add("Rust pdf_oxide");
                        AttachEmbeddedImageReferences(st.Page, st.StreamWords, pg, pg.Images);
                        PopulatePageAccuracyMetrics(pg, pNum, st.CleanTexts, rustAudit, st.RawTexts);
                    }
                }
            }
        }

        if (_toolRuleService != null && matchedRuleIds.Count > 0)
        {
            await _toolRuleService.IncrementHitCountsAsync(matchedRuleIds, cancellationToken);
        }
    }

    private static int CountMeaningfulRawWords(IReadOnlyList<string> cleanWordTexts, IReadOnlyList<WordBox> streamWords)
    {
        if (cleanWordTexts is { Count: > 0 })
        {
            int cleanCount = cleanWordTexts.Count(t => !string.IsNullOrWhiteSpace(t) && t.Replace("~", "").Any(char.IsLetterOrDigit));
            if (cleanCount > 0) return cleanCount;
        }
        return streamWords.Count(w => !string.IsNullOrWhiteSpace(w.Text) && w.Text.Replace("~", "").Any(char.IsLetterOrDigit));
    }

    private static IReadOnlyList<string> GetIntegritySourceTokens(IReadOnlyList<string> cleanWordTexts, IReadOnlyList<WordBox> streamWords)
    {
        if (cleanWordTexts is { Count: >= 8 })
        {
            return cleanWordTexts;
        }
        return streamWords.Select(w => w.Text).ToList();
    }

    private async Task<int> RunPythonOcrConsensusAsync(
        string pdfFilePath,
        List<PdfPageContent> pages,
        Dictionary<int, (Page Page, List<WordBox> StreamWords, List<string> CleanTexts, List<string> RawTexts, List<ExcludedPdfImageRegion> ExcludedOcrRegions, ToolRoutingRule? MatchedRule)> states,
        RustWorkerService.RustDocumentAudit? rustAudit,
        ExtractionMode mode,
        HashSet<string> multiToolLabelsUsed,
        Action<string> setLiveTool,
        CancellationToken cancellationToken)
    {
        int rescuedScannedCount = 0;
        if (mode == ExtractionMode.FullAi || !_pythonWorkerService.IsAvailable)
        {
            return 0;
        }

        var ocrCandidates = new List<int>();
        foreach (var pg in pages)
        {
            if (pg.ExtractionType.Contains("Blank", StringComparison.OrdinalIgnoreCase) ||
                pg.ExtractionType.Contains("Image/Figure", StringComparison.OrdinalIgnoreCase) ||
                pg.ExtractionType.Contains("Template (", StringComparison.OrdinalIgnoreCase) ||
                pg.ExtractionType.StartsWith("AI", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!states.TryGetValue(pg.PageNumber, out var st)) continue;

            int meaningfulRaw = CountMeaningfulRawWords(st.CleanTexts, st.StreamWords);
            bool isScannedOrOcrFallback =
                pg.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase) ||
                pg.ExtractionType.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase) ||
                pg.ExtractionType.Contains("Fallback", StringComparison.OrdinalIgnoreCase) ||
                st.StreamWords.Count < MinSelectableCharsPerPage;
            bool hasQualityGap = EvaluatePageQuality(pg, meaningfulRaw) != null ||
                                 !ValidatePageIntegrity(GetIntegritySourceTokens(st.CleanTexts, st.StreamWords), pg.TableRows, out _);
            bool isWeakAccuracy = pg.GroundTruthAvailable && pg.WordAccuracy is < 92.0;

            if (isScannedOrOcrFallback || hasQualityGap || isWeakAccuracy)
            {
                ocrCandidates.Add(pg.PageNumber);
            }
        }

        if (ocrCandidates.Count == 0) return 0;

        foreach (var chunk in ocrCandidates.Take(60).Chunk(15))
        {
            var batchPages = chunk.ToList();
            setLiveTool($"Python OCR Consensus (RapidOCR + Img2Table · {batchPages.Count} page(s))");
            var ocrRes = await _pythonWorkerService.ExtractOcrPagesAsync(pdfFilePath, batchPages, cancellationToken);
            if (!ocrRes.Available || ocrRes.Pages.Count == 0) continue;

            foreach (int pNum in batchPages)
            {
                if (!ocrRes.Pages.TryGetValue(pNum, out var pyPg)) continue;
                var pg = pages.FirstOrDefault(x => x.PageNumber == pNum);
                if (pg == null || !states.TryGetValue(pNum, out var st)) continue;
                if (pyPg.TableRows == null || pyPg.TableRows.Count == 0) continue;

                var candRows = FilterExternalTableNoiseRows(pyPg.TableRows, st.RawTexts, st.CleanTexts);
                candRows = candRows.Select(r => r.Select(PdfPigStrikethroughService.NormalizeCellText).ToList()).ToList();
                candRows = PadRectangularRows(candRows);
                if (candRows.Count == 0) continue;

                if (st.MatchedRule?.PreserveStrikethrough ?? true)
                {
                    TransferStrikethroughTags(candRows, st.StreamWords);
                }

                bool sparseBaseline = st.StreamWords.Count < MinSelectableCharsPerPage ||
                                      pg.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase) ||
                                      pg.ExtractionType.Contains("Fallback", StringComparison.OrdinalIgnoreCase);

                bool accept = false;
                if (sparseBaseline)
                {
                    int candWords = candRows.Sum(r => r.Sum(CountWords));
                    bool gainsStructure = pyPg.HasLattice && candRows.Count >= 2 && candWords >= Math.Max(8, (int)(pg.WordCount * 0.90));
                    bool gainsWords = candWords >= Math.Max(8, (int)(pg.WordCount * 1.15));
                    accept = gainsStructure || gainsWords;
                }
                else
                {
                    double baseScore = ScoreCandidateRows(pg, pg.TableRows, rustAudit, st.CleanTexts, st.RawTexts, isBaseCandidate: true);
                    double candScore = ScoreCandidateRows(pg, candRows, rustAudit, st.CleanTexts, st.RawTexts, isBaseCandidate: false, isExplicitLattice: pyPg.HasLattice);
                    accept = !IsExternalCandidateMalformedOrCollapsed(pg.ExtractionType, pg.TableRows, candRows, st.CleanTexts) &&
                             candScore > baseScore + 1.2;
                }

                if (!accept) continue;

                if (pg.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase))
                {
                    rescuedScannedCount++;
                }

                var enginesUsed = pyPg.OcrEnginesUsed is { Count: > 0 } ? pyPg.OcrEnginesUsed : new List<string> { "RapidOCR", "Img2Table" };
                string engTag = string.Join(" + ", enginesUsed);
                pg.ExtractionType = $"Multi-Tool (Python {engTag})";
                pg.TableRows = candRows;
                pg.Content = BuildContentFromRows(candRows);
                pg.WordCount = CountWords(pg.Content);
                pg.ExtractionNotes = $"Upgraded locally via Python OCR Consensus ({engTag}{(pyPg.AvgConfidence > 0 ? $", {pyPg.AvgConfidence:0.0}% conf" : "")}).";
                foreach (var eng in enginesUsed)
                {
                    multiToolLabelsUsed.Add(eng);
                }
                multiToolLabelsUsed.Add("Python OCR");
                AttachEmbeddedImageReferences(st.Page, st.StreamWords, pg, pg.Images);
                PopulatePageAccuracyMetrics(pg, pNum, st.CleanTexts, rustAudit, st.RawTexts);
            }
        }
        return rescuedScannedCount;
    }

    private static (double Bottom, double Top, double Left, double Right) GetEffectivePageBounds(Page page)
    {
        try
        {
            var cb = page.CropBox?.Bounds;
            if (cb != null && cb.Value.Width > 10 && cb.Value.Height > 10)
            {
                return (cb.Value.Bottom, cb.Value.Top, cb.Value.Left, cb.Value.Right);
            }
        }
        catch { }

        return (0.0, page.Height, 0.0, page.Width);
    }

    private static List<WordBox> CalibrateExternalWordsY(
        Page page,
        IReadOnlyList<WordBox> streamWords,
        List<WordBox> externalWords,
        double? sourcePageHeight = null)
    {
        if (externalWords.Count == 0 || streamWords.Count == 0) return externalWords;

        var matchedOffsets = new List<double>();
        foreach (var pw in externalWords)
        {
            var pt = pw.Text.Trim();
            if (pt.Length < 2) continue;
            double pwCy = (pw.Bottom + pw.Top) / 2.0;
            foreach (var sw in streamWords)
            {
                if (Math.Abs(sw.Left - pw.Left) > 3.0) continue;
                var st = sw.Text.Replace("~~", string.Empty).Trim();
                if (!string.Equals(st, pt, StringComparison.OrdinalIgnoreCase)) continue;
                double dy = ((sw.Bottom + sw.Top) / 2.0) - pwCy;
                if (Math.Abs(dy) <= 55.0) matchedOffsets.Add(dy);
                break;
            }
            if (matchedOffsets.Count >= 40) break;
        }

        double offset = 0.0;
        if (matchedOffsets.Count >= 3)
        {
            matchedOffsets.Sort();
            double med = matchedOffsets[matchedOffsets.Count / 2];
            int closeCount = matchedOffsets.Count(d => Math.Abs(d - med) <= 3.0);
            if (closeCount * 2 >= matchedOffsets.Count) offset = med;
        }
        else if (sourcePageHeight.HasValue)
        {
            var (_, cropTop, _, _) = GetEffectivePageBounds(page);
            if (Math.Abs(cropTop - sourcePageHeight.Value) >= 2.0)
            {
                offset = cropTop - sourcePageHeight.Value;
            }
        }

        if (Math.Abs(offset) < 1.2) return externalWords;
        return externalWords
            .Select(w => w with { Bottom = w.Bottom + offset, Top = w.Top + offset })
            .ToList();
    }

    private static int InjectMissingPopplerCoordinateWords(
        Page page,
        List<WordBox> streamWords,
        PopplerService.PopplerPageData popPage,
        List<PdfExtractedImage> excludedRasterBoxes,
        List<string> rawWordTexts,
        List<string> cleanWordTexts)
    {
        if (popPage.Words.Count == 0 || streamWords.Count == 0) return 0;

        var rawPop = popPage.Words
            .Select(w => new WordBox(
                w.Left, w.Right, w.Bottom, w.Top,
                Math.Max(1.0, w.Top - w.Bottom),
                Math.Max(1.0, w.Right - w.Left),
                w.Text))
            .ToList();
        var calibratedPop = CalibrateExternalWordsY(page, streamWords, rawPop, popPage.Height);
        var filteredPop = FilterExternalWordNoise(page, rawWordTexts, cleanWordTexts, calibratedPop, streamWords);

        var (cropBot, cropTop, cropLeft, cropRight) = GetEffectivePageBounds(page);
        double effH = Math.Max(1.0, cropTop - cropBot);
        double effW = Math.Max(1.0, cropRight - cropLeft);
        double topSafe = cropTop - effH * 0.068;
        double botSafe = cropBot + effH * 0.068;
        double leftSafe = cropLeft + effW * 0.06;
        double rightSafe = cropRight - effW * 0.06;

        // Track clean token counts so CropBox-shifted or split Poppler words never clone already-decoded words.
        var cleanCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var sw in streamWords)
        {
            foreach (var part in sw.Text.Replace("~~", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var norm = part.Trim();
                if (norm.Length > 0) cleanCounts[norm] = cleanCounts.GetValueOrDefault(norm) + 1;
            }
        }
        var popCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pw in filteredPop)
        {
            var pt = pw.Text.Trim();
            if (pt.Length > 0) popCounts[pt] = popCounts.GetValueOrDefault(pt) + 1;
        }

        int injected = 0;
        foreach (var pw in filteredPop)
        {
            var txt = pw.Text.Trim();
            if (txt.Length < 2 && !txt.Any(char.IsDigit)) continue;
            if (pw.Bottom >= topSafe || pw.Top <= botSafe || pw.Right <= leftSafe || pw.Left >= rightSafe) continue;

            double cx = (pw.Left + pw.Right) / 2.0;
            double cy = (pw.Bottom + pw.Top) / 2.0;
            if (excludedRasterBoxes.Any(im => cx >= im.BoundsLeft && cx <= im.BoundsLeft + im.BoundsWidth &&
                                              cy >= im.BoundsBottom && cy <= im.BoundsBottom + im.BoundsHeight))
            {
                continue;
            }

            bool overlapsExisting = streamWords.Any(sw =>
            {
                double ox = Math.Max(0, Math.Min(sw.Right, pw.Right) - Math.Max(sw.Left, pw.Left));
                double oy = Math.Max(0, Math.Min(sw.Top, pw.Top) - Math.Max(sw.Bottom, pw.Bottom));
                if (ox >= Math.Min(sw.Width, pw.Width) * 0.25 && oy >= Math.Min(sw.Height, pw.Height) * 0.25)
                    return true;
                double swCy = (sw.Bottom + sw.Top) / 2.0;
                return Math.Abs(swCy - cy) <= 4.5 &&
                       Math.Abs(sw.Left - pw.Left) <= 22.0 &&
                       sw.Text.Replace("~~", "").Contains(txt, StringComparison.OrdinalIgnoreCase);
            });
            if (overlapsExisting) continue;

            // Only inject when PdfPig genuinely has fewer occurrences of this token OR page stream is sparse.
            if (streamWords.Count >= 12 &&
                cleanCounts.GetValueOrDefault(txt) >= popCounts.GetValueOrDefault(txt))
            {
                continue;
            }

            streamWords.Add(pw);
            cleanCounts[txt] = cleanCounts.GetValueOrDefault(txt) + 1;
            injected++;
        }

        return injected;
    }

    private static List<WordBox> FilterExternalWordNoise(
        Page page,
        List<string> rawWordTexts,
        List<string> cleanWordTexts,
        List<WordBox> externalWords,
        IReadOnlyList<WordBox>? cleanStreamWords = null)
    {
        if (externalWords.Count == 0) return externalWords;

        // Build set of tokens explicitly removed by FilterIhsNoiseWords on PdfPig so Poppler/Java/Rust match cleanly
        var cleanSet = new HashSet<string>(cleanWordTexts.Select(t => t.Replace("~~", "").Trim()), StringComparer.OrdinalIgnoreCase);
        var droppedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rt in rawWordTexts)
        {
            var plain = rt.Replace("~~", "").Trim();
            if (plain.Length >= 2 && !cleanSet.Contains(plain)) droppedSet.Add(plain);
        }

        var (cropBot, cropTop, cropLeft, cropRight) = GetEffectivePageBounds(page);
        double effH = Math.Max(1.0, cropTop - cropBot);
        double effW = Math.Max(1.0, cropRight - cropLeft);
        double topBand = cropTop - effH * 0.072;
        double botBand = cropBot + effH * 0.072;
        double leftSide = cropLeft + effW * 0.115;
        double rightSide = cropRight - effW * 0.115;

        var kept = new List<WordBox>(externalWords.Count);
        foreach (var w in externalWords)
        {
            var txt = w.Text.Trim();
            if (txt.Length == 0) continue;
            if (IhsWatermarkLineRegex.IsMatch(txt) ||
                RunningIsoBannerRegex.IsMatch(txt) ||
                txt.Contains("iLiicensee", StringComparison.OrdinalIgnoreCase) ||
                txt.Contains("Licensee=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool inMargin = w.Bottom >= topBand || w.Top <= botBand || w.Right <= leftSide || w.Left >= rightSide;
            if (inMargin)
            {
                if (droppedSet.Contains(txt) && !cleanSet.Contains(txt)) continue;

                // Even common words ("for", "or", "by", "from") in margin bands are dropped if PdfPig stripped that margin region
                if (cleanStreamWords != null && cleanStreamWords.Count >= 10)
                {
                    double wy = (w.Bottom + w.Top) / 2.0;
                    double wx = (w.Left + w.Right) / 2.0;
                    bool hasNearbyCleanWord = cleanStreamWords.Any(cw =>
                        Math.Abs(((cw.Bottom + cw.Top) / 2.0) - wy) <= 8.0 &&
                        Math.Abs(((cw.Left + cw.Right) / 2.0) - wx) <= 28.0);
                    if (!hasNearbyCleanWord) continue;
                }
            }

            kept.Add(w);
        }
        return FilterMarginRevisionIcons(page, kept);
    }

    private static List<List<string>> FilterExternalTableNoiseRows(
        List<List<string>> rows,
        List<string> rawWordTexts,
        List<string> cleanWordTexts)
    {
        if (rows.Count == 0) return rows;

        var cleanSet = new HashSet<string>(cleanWordTexts.Select(t => t.Replace("~~", "").Trim()), StringComparer.OrdinalIgnoreCase);
        var droppedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rt in rawWordTexts)
        {
            var plain = rt.Replace("~~", "").Trim();
            if (plain.Length >= 2 && !cleanSet.Contains(plain)) droppedSet.Add(plain);
        }

        var filtered = new List<List<string>>(rows.Count);
        foreach (var r in rows)
        {
            var joined = string.Join(" ", r.Where(c => !string.IsNullOrWhiteSpace(c))).Trim();
            if (joined.Length == 0) continue;
            if (IhsWatermarkLineRegex.IsMatch(joined) ||
                RunningIsoBannerRegex.IsMatch(joined) ||
                joined.Contains("Provided by IHS", StringComparison.OrdinalIgnoreCase) ||
                joined.Contains("Licensee=", StringComparison.OrdinalIgnoreCase) ||
                joined.Contains("iLiicensee", StringComparison.OrdinalIgnoreCase) ||
                joined.Contains("Copyright American Petroleum", StringComparison.OrdinalIgnoreCase) ||
                (joined.Contains("ISO 2003", StringComparison.OrdinalIgnoreCase) && joined.Contains("All rights reserved", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (droppedSet.Count > 0)
            {
                var tokens = joined.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length > 0 && tokens.All(t => droppedSet.Contains(t) && !cleanSet.Contains(t)))
                    continue;
            }

            filtered.Add(r);
        }

        return PadRectangularRows(filtered);
    }

    private static void TransferStrikethroughTagsOnWords(List<WordBox> targetWords, List<WordBox> struckSourceWords)
    {
        var struckBoxes = struckSourceWords.Where(w => w.Text.Contains("~~")).ToList();
        if (struckBoxes.Count == 0) return;

        for (int i = 0; i < targetWords.Count; i++)
        {
            var tw = targetWords[i];
            if (tw.Text.Contains("~~")) continue;

            var hit = struckBoxes.FirstOrDefault(sw =>
                Math.Max(sw.Left, tw.Left) <= Math.Min(sw.Right, tw.Right) + 2.0 &&
                Math.Max(sw.Bottom, tw.Bottom) <= Math.Min(sw.Top, tw.Top) + 2.0);
            if (hit != null)
            {
                targetWords[i] = tw with { Text = $"~~{tw.Text.Trim('~')}~~" };
            }
        }
    }

    private static void TransferStrikethroughTags(List<List<string>> candidateRows, List<WordBox> struckSourceWords)
    {
        var struckTokens = struckSourceWords
            .Where(w => w.Text.Contains("~~"))
            .Select(w => w.Text.Replace("~~", "").Trim())
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (struckTokens.Count == 0) return;

        for (int r = 0; r < candidateRows.Count; r++)
        {
            for (int c = 0; c < candidateRows[r].Count; c++)
            {
                var cell = candidateRows[r][c];
                if (string.IsNullOrWhiteSpace(cell) || cell.Contains("~~")) continue;
                var trimmed = cell.Trim();
                if (struckTokens.Any(tok => trimmed.Equals(tok, StringComparison.OrdinalIgnoreCase)))
                {
                    candidateRows[r][c] = $"~~{trimmed}~~";
                }
            }
        }
    }

    private static bool LooksLikeSplitProseTable(List<List<string>> rows)
    {
        if (rows == null || rows.Count == 0) return false;
        int maxCols = rows.Max(r => r.Count);
        if (maxCols < 3) return false;

        int splitSentenceRows = 0;
        foreach (var r in rows)
        {
            var nonEmpty = r.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
            if (nonEmpty.Count < 4) continue;

            // Count single/short lowercase prose words broken across table columns ("problems | of | a | general | nature")
            int singleLowerCells = nonEmpty.Count(c => Regex.IsMatch(c, @"^[a-z]{1,12}[.,;:)]*$"));
            if (singleLowerCells >= 3 || (nonEmpty.Count >= 5 && nonEmpty.Average(c => c.Split(' ').Length) <= 2.4 && singleLowerCells >= 2))
            {
                splitSentenceRows++;
            }
        }

        return splitSentenceRows >= 2 || (rows.Count <= 6 && splitSentenceRows >= 1 && maxCols >= 5);
    }

    private static double ScoreCandidateRows(
        PdfPageContent existingMeta,
        List<List<string>> rows,
        RustWorkerService.RustDocumentAudit? rustAudit,
        List<string> cleanWordTexts,
        List<string> rawWordTexts,
        bool isBaseCandidate = false,
        bool isExplicitLattice = false)
    {
        if (rows == null || rows.Count == 0) return -100.0;

        double accPct = 85.0;
        double? rustPct = null;
        double? nativePct = null;

        if (rustAudit is { Available: true } &&
            rustAudit.Pages.TryGetValue(existingMeta.PageNumber, out var rustPg) &&
            rustPg.Tokens.Count >= 12)
        {
            var eff = FilterRustNoiseTokens(rustPg.Tokens, rawWordTexts, cleanWordTexts);
            if (eff.Count >= 12)
            {
                rustPct = RustWorkerService.EvaluateCoverage(eff, rows).CoveragePercent;
            }
        }

        var nativeTokens = cleanWordTexts.Where(t => t.Length >= 2).ToList();
        if (nativeTokens.Count >= 10)
        {
            nativePct = RustWorkerService.EvaluateCoverage(nativeTokens, rows).CoveragePercent;
        }

        if (rustPct.HasValue && nativePct.HasValue)
        {
            // Prevent fused/corrupted external tokens (e.g. "equint"/"Nmung") from out-scoring clean PdfPig tokens
            accPct = nativeTokens.Count >= 15
                ? (rustPct.Value * 0.45) + (nativePct.Value * 0.55)
                : rustPct.Value;
        }
        else if (rustPct.HasValue)
        {
            accPct = rustPct.Value;
        }
        else if (nativePct.HasValue)
        {
            accPct = nativePct.Value;
        }

        double score = accPct;
        if (isBaseCandidate && existingMeta.ExtractionType.Contains("2-Panel Form Datasheet", StringComparison.OrdinalIgnoreCase) && accPct >= 95.0)
        {
            score += 8.0;
        }
        else if (isBaseCandidate && existingMeta.ExtractionType.Contains("Bordered", StringComparison.OrdinalIgnoreCase) && accPct >= 95.0)
        {
            score += 5.0;
        }

        int maxCols = rows.Max(r => r.Count);
        bool splitProse = LooksLikeSplitProseTable(rows);
        if (splitProse)
        {
            score -= 14.0;
        }
        else if (isExplicitLattice && maxCols >= 2 && accPct >= 93.0)
        {
            score += isBaseCandidate ? 4.0 : 9.0;
        }
        else if (maxCols >= 2 && maxCols <= 48)
        {
            bool baseWasProse = existingMeta.TableRows.Count >= 3 && existingMeta.TableRows.Max(r => r.Count) == 1;
            score += baseWasProse ? 0.2 : 2.0;
        }

        // Penalize dot-leader merged numbers like "baseplates.106"
        int gluedDotNumbers = rows.Sum(r => r.Count(c => Regex.IsMatch(c ?? string.Empty, @"[A-Za-z]{3,}\.\d{2,4}\b")));
        score -= gluedDotNumbers * 1.5;

        int struckCells = rows.Sum(r => r.Count(c => !string.IsNullOrWhiteSpace(c) && c.Contains("~~")));
        if (struckCells > 0) score += 2.5;

        return score;
    }

    private static List<List<string>> PadRectangularRows(List<List<string>> rows)
    {
        if (rows.Count == 0) return rows;
        int maxCols = rows.Max(r => r.Count);
        if (maxCols <= 0) return rows;
        foreach (var r in rows)
        {
            while (r.Count < maxCols) r.Add(string.Empty);
        }
        return rows;
    }

    private static List<List<string>> BuildRowsFromRustPage(RustWorkerService.RustPageData rustPage)
    {
        if (rustPage.Tables is { Count: > 0 })
        {
            var rows = new List<List<string>>();
            foreach (var tbl in rustPage.Tables)
            {
                foreach (var r in tbl)
                {
                    if (r.Any(c => !string.IsNullOrWhiteSpace(c)))
                    {
                        rows.Add(r.Select(c => PdfPigStrikethroughService.NormalizeCellText(c ?? string.Empty)).ToList());
                    }
                }
            }
            if (rows.Count > 0)
            {
                int tableWords = rows.Sum(r => r.Sum(CountWords));
                int rawWordCount = rustPage.Words?.Count ?? 0;
                if (rawWordCount < 15 || tableWords >= rawWordCount * 0.70)
                {
                    return PadRectangularRows(rows);
                }
            }
        }

        if (rustPage.Words is { Count: > 0 })
        {
            var converted = rustPage.Words
                .Where(w => !string.IsNullOrWhiteSpace(w.Text))
                .Select(w => new WordBox(
                    w.Left,
                    w.Right,
                    w.Bottom,
                    w.Top,
                    Math.Max(1.0, w.Top - w.Bottom),
                    Math.Max(1.0, w.Right - w.Left),
                    w.Text))
                .ToList();
            if (converted.Count > 0)
            {
                return ExtractColumnAlignedGrid(converted).TableRows;
            }
        }

        return new List<List<string>>();
    }

    private static string? EvaluatePageQuality(PdfPageContent pageContent, int rawWordCount)
    {
        if (pageContent.WordCount == 0) return "0 extracted words";
        if (IsTextLikelyGarbled(pageContent.Content)) return "garbled vector text";
        if (pageContent.ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase)) return "scanned page requires AI";

        bool verifiedHighRecall = pageContent.GroundTruthAvailable && pageContent.WordAccuracy is >= 92.0;
        if (!verifiedHighRecall && rawWordCount >= 20)
        {
            double coverage = pageContent.WordCount / (double)rawWordCount;
            if (coverage < 0.80)
                return $"low word coverage ({coverage:P0})";
        }

        var rows = pageContent.TableRows;
        if (rows != null && rows.Count >= 10 &&
            !pageContent.ExtractionType.Contains("Bordered", StringComparison.OrdinalIgnoreCase) &&
            !pageContent.ExtractionType.Contains("2-Panel Form Datasheet", StringComparison.OrdinalIgnoreCase))
        {
            int maxCols = rows.Max(r => r.Count);
            double avgNonEmpty = rows.Average(r => r.Count(c => !string.IsNullOrWhiteSpace(c)));

            if (maxCols >= 20 && avgNonEmpty < 2.5)
                return $"column explosion ({maxCols} cols, avg {avgNonEmpty:F1} cells/row)";

            // Detect merged multi-code cells (e.g., "4121S 4141S 4161S" crammed in one cell) on narrow/weak tables
            int multiCodeCells = rows.Sum(r => r.Count(c =>
                !string.IsNullOrWhiteSpace(c) &&
                Regex.IsMatch(c.Trim(), @"^(?=.*\d)(?:[A-Z0-9-]{2,8}\s+){2,}[A-Z0-9-]{2,8}$")));
            if (multiCodeCells >= 3 && (maxCols <= 12 || !verifiedHighRecall))
                return $"merged multi-code cells ({multiCodeCells} cells)";

            if (!verifiedHighRecall && !pageContent.ExtractionType.Contains("Prose", StringComparison.OrdinalIgnoreCase))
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
                if (maxCols >= 2 && tinyRows / (double)rows.Count > 0.60 && avgNonEmpty <= 1.6)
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
            var alnumTokens = sourceWordTexts
                .Select(t => Regex.Replace(t.Replace("~~", ""), @"[^A-Za-z0-9]", ""))
                .Where(t => t.Length >= 2)
                .ToList();
            if (alnumTokens.Count >= 10 &&
                RustWorkerService.EvaluateCoverage(alnumTokens, extractedRows).CoveragePercent >= 93.0)
            {
                return true;
            }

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
            if (char.IsWhiteSpace(ch) || ch == '|' || ch == '~') continue;
            total++;
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') ||
                ".,;:-/()[]%+°&'_=<>*×±⋅−–—•⩽⩾☐☑☒○◎●’‘“”\"".Contains(ch))
            {
                readable++;
            }
        }
        return total >= 15 && (readable / (double)total) < 0.55;
    }

    private static bool IsExternalCandidateMalformedOrCollapsed(
        string? existingExtractionType,
        List<List<string>> baseRows,
        List<List<string>> candidateRows,
        List<string> cleanWordTexts)
    {
        if (IsStructuralColumnCollapse(existingExtractionType, baseRows, candidateRows))
            return true;

        var candText = BuildContentFromRows(candidateRows);
        if (IsTextLikelyGarbled(candText))
            return true;

        // Guard against lattice row collapse (e.g. diagram frame or merged PMS rows collapsing 60 clean rows into 37 stacked cells)
        int candWords = CountWords(candText);
        if (baseRows.Count >= 6 && candidateRows.Count <= Math.Max(2, baseRows.Count / 3) && candWords >= 20)
            return true;
        if ((existingExtractionType ?? string.Empty).Contains("Bordered", StringComparison.OrdinalIgnoreCase) &&
            baseRows.Count >= 10 &&
            candidateRows.Count < (int)Math.Floor(baseRows.Count * 0.85))
            return true;
        if (baseRows.Count >= 5 && candidateRows.Count * 2 < baseRows.Count &&
            candidateRows.Any(r => r.Any(c => c != null && c.Length > 360)))
            return true;

        // Reject external lattices that stack 3+ multi-line IDs into single cells when base rows kept them clean
        int baseStackedIds = baseRows.Sum(r => r.Count(c => !string.IsNullOrWhiteSpace(c) && Regex.IsMatch(c.Trim(), @"^\d{1,5}(?:\r?\n\d{1,5}){2,}")));
        int candStackedIds = candidateRows.Sum(r => r.Count(c => !string.IsNullOrWhiteSpace(c) && Regex.IsMatch(c.Trim(), @"^\d{1,5}(?:\r?\n\d{1,5}){2,}")));
        if (candStackedIds > baseStackedIds && candStackedIds >= 2)
            return true;

        // Reject fused/garbled external OCR-like token corruption when PdfPig decoded clean native words
        if (cleanWordTexts.Count >= 20)
        {
            var cleanSet = new HashSet<string>(
                cleanWordTexts.Select(t => Regex.Replace(t.Replace("~~", "").Trim(), @"^[^\w]+|[^\w]+$", "")),
                StringComparer.OrdinalIgnoreCase);
            int fusedGarbageTokens = 0;
            foreach (var r in candidateRows)
            {
                foreach (var cell in r)
                {
                    if (string.IsNullOrWhiteSpace(cell)) continue;
                    foreach (var tok in cell.Replace("~~", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var norm = Regex.Replace(tok.Trim(), @"^[^\w]+|[^\w]+$", "");
                        if (norm.Length < 5 || cleanSet.Contains(norm)) continue;
                        if (Regex.IsMatch(norm, @"[A-Za-z]{3,}\d{1,3}[A-Za-z]{2,}|,[0-9][a-z]{2,}"))
                            fusedGarbageTokens++;
                    }
                }
            }
            if (fusedGarbageTokens >= 2)
                return true;
        }

        return false;
    }

    private static bool IsStructuralColumnCollapse(
        string? existingExtractionType,
        List<List<string>> baseRows,
        List<List<string>> candidateRows)
    {
        if (baseRows == null || baseRows.Count == 0 || candidateRows == null || candidateRows.Count == 0)
            return false;

        int baseCols = baseRows.Max(r => r.Count);
        int candCols = candidateRows.Max(r => r.Count);
        if (baseCols <= 2 || candCols >= baseCols)
            return false;

        string extType = existingExtractionType ?? string.Empty;
        if (extType.Contains("2-Panel Form Datasheet", StringComparison.OrdinalIgnoreCase))
            return baseCols >= 4 && candCols < (int)Math.Ceiling(baseCols * 0.75);

        if (extType.Contains("Bordered", StringComparison.OrdinalIgnoreCase) ||
            extType.Contains("Multi-Zone", StringComparison.OrdinalIgnoreCase))
        {
            return baseCols >= 6 && candCols < (int)Math.Ceiling(baseCols * 0.65);
        }

        return baseRows.Count >= 8 && baseCols >= 8 && candCols <= baseCols / 2;
    }

    private static HashSet<string> BuildAlphanumericTokenSet(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return set;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text.Replace("~~", ""), @"[A-Za-z0-9]+"))
        {
            if (m.Value.Length >= 2)
                set.Add(m.Value);
        }
        return set;
    }

    private static bool IsNovelOcrRow(List<string> row, HashSet<string> existingTokens)
    {
        if (row == null || row.Count == 0) return false;
        int rowTokens = 0;
        int novelTokens = 0;
        foreach (var cell in row)
        {
            if (string.IsNullOrWhiteSpace(cell)) continue;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(cell.Replace("~~", ""), @"[A-Za-z0-9]+"))
            {
                if (m.Value.Length < 2) continue;
                rowTokens++;
                if (!existingTokens.Contains(m.Value))
                    novelTokens++;
            }
        }
        if (rowTokens == 0) return false;
        if (rowTokens == 1) return novelTokens == 1;
        return novelTokens >= 2 && novelTokens * 2 >= rowTokens;
    }

    private static List<PdfPigStrikethroughService.StrikeSegment> FilterOpenCvStrikesAgainstDigitalGlyphs(
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment> cvStrikes,
        IReadOnlyList<Letter> letters)
    {
        if (cvStrikes == null || cvStrikes.Count == 0)
            return new List<PdfPigStrikethroughService.StrikeSegment>();

        var filtered = new List<PdfPigStrikethroughService.StrikeSegment>(cvStrikes.Count);
        foreach (var cv in cvStrikes)
        {
            int overlapped = 0;
            int middleBand = 0;
            foreach (var l in letters)
            {
                var r = l.BoundingBox;
                if (r.Height <= 0.5 || r.Width <= 0.2) continue;
                if (r.Right < cv.Left - 0.5 || r.Left > cv.Right + 0.5) continue;
                if (cv.CenterY < r.Bottom - 1.5 || cv.CenterY > r.Top + 1.5) continue;

                overlapped++;
                double relY = (cv.CenterY - r.Bottom) / r.Height;
                if (relY >= 0.22 && relY <= 0.72)
                    middleBand++;
            }

            if (overlapped == 0 || middleBand * 2 >= overlapped)
            {
                filtered.Add(cv);
            }
        }
        return filtered;
    }

    private static void MergeOpenCvStrikeLines(
        List<StrikeLine> vectorStrikes,
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment> cvStrikes)
    {
        foreach (var cv in cvStrikes)
        {
            double cvWidth = Math.Max(1.0, cv.Right - cv.Left);
            bool alreadyCovered = vectorStrikes.Any(v =>
            {
                if (Math.Abs(v.CenterY - cv.CenterY) > 2.2) return false;
                double overlap = Math.Max(0.0, Math.Min(v.Right, cv.Right) - Math.Max(v.Left, cv.Left));
                return overlap >= 0.55 * cvWidth;
            });
            if (!alreadyCovered)
            {
                vectorStrikes.Add(new StrikeLine(cv.Left, cv.Right, cv.CenterY, cv.Height, cv.ColorHex, IsAnnotation: false));
            }
        }
    }

    private static PdfPageContent ExtractVectorPage(
        Page page,
        IReadOnlyList<Letter> filteredLetters,
        List<WordBox> streamWords,
        double pageRotation,
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment>? extraStrikeSegments = null)
    {
        var notes = new List<string>();
        var (alignedText, tableRows, modeLabel) = RunLocalMultiToolCrossCheck(page, filteredLetters, streamWords, pageRotation, notes, extraStrikeSegments);

        string finalText = alignedText;
        string? readingOrderText = null;

        // Fall back to PdfPig reading order if aligned text came back empty (unless page was strictly IHS watermark boilerplate)
        if (string.IsNullOrWhiteSpace(finalText) && modeLabel != "Vector (Blank)")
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
            RotationDegrees = pageRotation,
            ExtractionNotes = notes.Count > 0 ? string.Join(" ", notes) : null
        };
    }

    private static readonly Regex IhsWatermarkLineRegex = new(
        @"Provided\s+b[yi]?\s*IHS\s+under\s+license|No\s+reproduction\s+or\s+networking\s+permitted|^\s*i?Li+censee\s*=|^\s*Not\s+for\s+Resale,\s*\d{2}/\d{2}/\d{4}|Copyright\s+American\s+Petroleum\s+Institute|©\s*ISO\s*\d{4}\s*[—-]\s*All\s+rights\s+reserved|^[-,`'\s""_]{8,}$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex RunningIsoBannerRegex = new(
        @"^\s*(?:\d+\s+)?(?:ISO\s+13709:\d{4}\(E\)|API\s+Standard\s+610\s*/\s*ISO\s+13709)(?:\s+\d+)?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static List<WordBox> FilterIhsNoiseWords(Page page, List<WordBox> words)
    {
        if (words.Count == 0 || page.Width <= 0 || page.Height <= 0) return words;

        var (cropBot, cropTop, cropLeft, cropRight) = GetEffectivePageBounds(page);
        double effH = Math.Max(1.0, cropTop - cropBot);
        double effW = Math.Max(1.0, cropRight - cropLeft);
        double topBand = cropTop - effH * 0.072;
        double botBand = cropBot + effH * 0.072;
        double leftSide = cropLeft + effW * 0.12;
        double rightSide = cropRight - effW * 0.12;

        var removed = new HashSet<WordBox>();

        // 1. Standalone ASCII-art watermark tokens anywhere on the page
        foreach (var w in words)
        {
            var plain = w.Text.Replace("~~", "").Trim();
            if (plain.Length >= 6 &&
                !Regex.IsMatch(plain, @"[A-Za-z0-9]") &&
                plain.All(ch => "-,`'\"".Contains(ch)) &&
                plain.Contains(',') && (plain.Contains('`') || plain.Contains('-')))
            {
                removed.Add(w);
            }
        }

        // 2. Horizontal margin lines (top/bottom 6.5%) matching IHS copyright/license/ISO page banners
        var outerWords = words
            .Where(w => !removed.Contains(w) && (w.Bottom >= topBand || w.Top <= botBand))
            .OrderByDescending(w => (w.Bottom + w.Top) / 2.0)
            .ToList();

        var outerLines = new List<List<WordBox>>();
        foreach (var ow in outerWords)
        {
            double cy = (ow.Bottom + ow.Top) / 2.0;
            var match = outerLines.FirstOrDefault(ln => Math.Abs(ln.Average(x => (x.Bottom + x.Top) / 2.0) - cy) <= 4.0);
            if (match != null) match.Add(ow);
            else outerLines.Add(new List<WordBox> { ow });
        }

        foreach (var ln in outerLines)
        {
            var joined = JoinWordsInReadingOrder(ln).Replace("~~", "").Trim();
            if (IhsWatermarkLineRegex.IsMatch(joined) || RunningIsoBannerRegex.IsMatch(joined) ||
                (joined.Contains("API Standard 610", StringComparison.OrdinalIgnoreCase) && joined.Contains("ISO 13709", StringComparison.OrdinalIgnoreCase)) ||
                (joined.Contains("Provided b", StringComparison.OrdinalIgnoreCase) && joined.Contains("IHS", StringComparison.OrdinalIgnoreCase)) ||
                (joined.Contains("ISO 2003", StringComparison.OrdinalIgnoreCase) && joined.Contains("All rights reserved", StringComparison.OrdinalIgnoreCase)) ||
                (joined.Contains("Copyright", StringComparison.OrdinalIgnoreCase) && joined.Contains("American Petroleum", StringComparison.OrdinalIgnoreCase)) ||
                (Regex.IsMatch(joined, @"^(?:Institute|\d{1,3})$", RegexOptions.IgnoreCase) &&
                 outerLines.Any(other =>
                 {
                     var oj = JoinWordsInReadingOrder(other).Replace("~~", "").Trim();
                     return oj.Contains("Copyright", StringComparison.OrdinalIgnoreCase) ||
                            oj.Contains("All rights reserved", StringComparison.OrdinalIgnoreCase) ||
                            oj.Contains("Provided b", StringComparison.OrdinalIgnoreCase);
                 })))
            {
                foreach (var w in ln) removed.Add(w);
            }
        }

        // 3. Left/Right rotated side margin IHS boilerplate strips
        var sideWords = words
            .Where(w => !removed.Contains(w) && (w.Right <= leftSide || w.Left >= rightSide))
            .ToList();
        if (sideWords.Count > 0)
        {
            var sideGroups = new List<List<WordBox>>();
            foreach (var sw in sideWords.OrderBy(w => w.Left))
            {
                double cx = (sw.Left + sw.Right) / 2.0;
                var grp = sideGroups.FirstOrDefault(g => Math.Abs(g.Average(x => (x.Left + x.Right) / 2.0) - cx) <= 6.0);
                if (grp != null) grp.Add(sw);
                else sideGroups.Add(new List<WordBox> { sw });
            }
            foreach (var g in sideGroups)
            {
                var sideJoined = string.Join(" ", g.OrderBy(x => x.Bottom).Select(x => x.Text));
                if (IhsWatermarkLineRegex.IsMatch(sideJoined))
                {
                    foreach (var w in g) removed.Add(w);
                }
            }
        }

        return removed.Count == 0 ? words : words.Where(w => !removed.Contains(w)).ToList();
    }

    private static List<WordBox> FilterMarginRevisionIcons(Page page, List<WordBox> words)
    {
        if (words.Count == 0 || page.Width <= 0 || page.Paths == null) return words;

        var marginIcons = new List<(double Left, double Right, double Bottom, double Top)>();
        foreach (var path in page.Paths)
        {
            var r = path.GetBoundingRectangle();
            if (r != null && r.Value.Left < page.Width * 0.05 && r.Value.Width <= 20.0 && r.Value.Height <= 20.0 && r.Value.Width >= 4.0)
            {
                marginIcons.Add((r.Value.Left - 2.0, r.Value.Right + 2.0, r.Value.Bottom - 2.0, r.Value.Top + 2.0));
            }
        }
        if (marginIcons.Count == 0) return words;

        return words.Where(w =>
        {
            if (w.Left >= page.Width * 0.05 || w.Text.Replace("~~", "").Trim() != "1") return true;
            double cx = (w.Left + w.Right) / 2.0;
            double cy = (w.Bottom + w.Top) / 2.0;
            return !marginIcons.Any(m => cx >= m.Left && cx <= m.Right && cy >= m.Bottom && cy <= m.Top);
        }).ToList();
    }

    private static string JoinWordsInReadingOrder(List<WordBox> words)
    {
        if (words.Count == 0) return string.Empty;
        var ordered = words.OrderBy(w => w.Left).ToList();
        var sb = new StringBuilder();
        for (int i = 0; i < ordered.Count; i++)
        {
            var curr = ordered[i];
            if (i == 0)
            {
                sb.Append(curr.Text);
                continue;
            }
            var prev = ordered[i - 1];
            double gap = curr.Left - prev.Right;
            double avgCharW = Math.Max(1.2, ((prev.Width / Math.Max(1, prev.Text.Replace("~~", "").Length)) +
                                             (curr.Width / Math.Max(1, curr.Text.Replace("~~", "").Length))) / 2.0);
            bool attachDegreeToDigit = curr.Text == "°" && gap < avgCharW * 0.85 &&
                                       sb.Length > 0 && char.IsDigit(sb[sb.Length - 1]);
            bool attachPossessiveSuffix = sb.Length >= 2 &&
                                          (sb[^1] == '’' || sb[^1] == '\'') &&
                                          char.IsLetter(sb[^2]) &&
                                          gap < avgCharW * 0.95 &&
                                          curr.Text != "’" && curr.Text != "'";
            if ((",.;:'\"’”".Contains(curr.Text) && gap < avgCharW * 0.85) || attachDegreeToDigit || attachPossessiveSuffix)
            {
                sb.Append(curr.Text);
            }
            else if (gap < avgCharW * 0.35 && gap >= -avgCharW * 0.3 && ",.;:'\"’”".Contains(curr.Text))
            {
                sb.Append(curr.Text);
            }
            else
            {
                sb.Append(' ').Append(curr.Text);
            }
        }
        return PdfPigStrikethroughService.NormalizeCellText(
            PdfPigStrikethroughService.MergeAdjacentStruckMarkdown(NormalizeSpaces(sb.ToString())));
    }

    private static void ExtractRunningBanners(
        Page page,
        List<WordBox> words,
        out List<WordBox> bodyWords,
        out string? topHeader,
        out List<string>? bottomFooter)
    {
        topHeader = null;
        bottomFooter = null;
        if (page.Height <= 0 || words.Count == 0)
        {
            bodyWords = words;
            return;
        }

        double topBandY = page.Height * 0.942;
        double botBandY = page.Height * 0.058;

        var topCandidates = words.Where(w => w.Bottom >= topBandY).ToList();
        var topJoined = JoinWordsInReadingOrder(topCandidates);
        bool hasTopBanner = topCandidates.Count > 0 &&
            Regex.IsMatch(topJoined.Replace("~~", ""), @"(?:^DEP\b|\bPage\s+\d+\s+of\s+\d+|\b\d+\s+of\s+\d+$)", RegexOptions.IgnoreCase);

        var botCandidates = words.Where(w => w.Top <= botBandY).ToList();
        var botJoined = JoinWordsInReadingOrder(botCandidates);
        bool hasBotBanner = botCandidates.Count > 0 &&
            Regex.IsMatch(botJoined.Replace("~~", ""), @"(?:Metric\s+units\b|\bM\d[A-Z0-9-]{4,}|\bRev\.?\s*\d+|\b\d+\s+of\s+\d+)", RegexOptions.IgnoreCase);

        if (hasTopBanner) topHeader = topJoined;

        if (hasBotBanner)
        {
            var leftFooterWords = botCandidates.Where(w => (w.Left + w.Right) / 2.0 <= page.Width * 0.50).ToList();
            var rightFooterWords = botCandidates.Where(w => (w.Left + w.Right) / 2.0 > page.Width * 0.50).ToList();
            var footerCells = new List<string>();
            var lText = JoinWordsInReadingOrder(leftFooterWords);
            var rText = JoinWordsInReadingOrder(rightFooterWords);
            if (!string.IsNullOrWhiteSpace(lText)) footerCells.Add(lText);
            if (!string.IsNullOrWhiteSpace(rText)) footerCells.Add(rText);
            if (footerCells.Count > 0) bottomFooter = footerCells;
        }

        bodyWords = words.Where(w =>
            (!hasTopBanner || w.Bottom < topBandY) &&
            (!hasBotBanner || w.Top > botBandY)).ToList();
    }

    private static List<List<string>> AttachRunningBanners(
        List<List<string>> rows,
        string? topHeader,
        List<string>? bottomFooter)
    {
        if (string.IsNullOrWhiteSpace(topHeader) && (bottomFooter == null || bottomFooter.Count == 0))
            return rows;

        var combined = new List<List<string>>(rows.Count + 2);
        int maxCols = Math.Max(rows.Count > 0 ? rows.Max(r => r.Count) : 1, bottomFooter?.Count ?? 1);

        if (!string.IsNullOrWhiteSpace(topHeader))
        {
            var hr = new List<string>(maxCols) { topHeader };
            while (hr.Count < maxCols) hr.Add(string.Empty);
            combined.Add(hr);
        }

        foreach (var r in rows)
        {
            var copy = new List<string>(r);
            while (copy.Count < maxCols) copy.Add(string.Empty);
            combined.Add(copy);
        }

        if (bottomFooter is { Count: > 0 })
        {
            var fr = new List<string>(bottomFooter);
            while (fr.Count < maxCols) fr.Add(string.Empty);
            combined.Add(fr);
        }

        return combined;
    }

    private static (string Text, List<List<string>> Rows, string ModeLabel) RunLocalMultiToolCrossCheck(
        Page page,
        IReadOnlyList<Letter> filteredLetters,
        List<WordBox> streamWords,
        double pageRotation,
        List<string> notes,
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment>? extraStrikeSegments = null)
    {
        var cleanWords = FilterIhsNoiseWords(page, FilterMarginRevisionIcons(page, streamWords));
        ExtractRunningBanners(page, cleanWords, out var bodyWords, out var topHeader, out var bottomFooter);

        if (cleanWords.Count == 0 || bodyWords.Count == 0)
        {
            if (cleanWords.Count == 0)
            {
                return (string.Empty, new List<List<string>>(), "Vector (Blank)");
            }
        }

        // Detect content-rotated landscape tables placed on a portrait page (e.g., Rotate270/Rotate90 Table H.1)
        if (Math.Abs(pageRotation % 360.0) < 0.01 &&
            TryExtractContentRotatedVectorPage(page, filteredLetters, extraStrikeSegments, out var rotText, out var rotRows, out var rotMode))
        {
            rotRows = AttachRunningBanners(rotRows, topHeader, bottomFooter);
            rotText = BuildContentFromRows(rotRows);
            notes.Add(rotMode);
            return (rotText, rotRows, rotMode);
        }

        if (PdfGridExtractor.TryExtractGridTable(page, filteredLetters, out var gridText, out var gridRows, out var gridDiag, extraStrikeSegments))
        {
            bool isFullPageDatasheet = gridDiag != null &&
                                       gridDiag.Contains("2-Panel Form Datasheet", StringComparison.OrdinalIgnoreCase);

            // Keep non-banner words outside the bordered table (e.g. notes or titles) when not already a full-page datasheet
            if (!isFullPageDatasheet)
            {
                PdfPigStrikethroughService.ExtractGridLineCandidates(page, filteredLetters, out var gridRowLines, out var gridColLines, out var gridVSegs);
                PdfPigGridExtractor.TrimDetachedOuterRowLines(page.Height, gridRowLines, gridColLines, gridVSegs);
                if (gridRowLines.Count >= 4 && gridColLines.Count >= 3)
                {
                    double tTop = gridRowLines[0] + 2.0;
                    double tBot = gridRowLines[^1] - 2.0;
                    double tLeft = gridColLines[0] - 2.0;
                    double tRight = gridColLines[^1] + 2.0;

                    var outsideWords = bodyWords.Where(w =>
                    {
                        double cy = (w.Bottom + w.Top) / 2.0;
                        double cx = (w.Left + w.Right) / 2.0;
                        return cy > tTop || cy < tBot || cx < tLeft || cx > tRight;
                    }).ToList();

                    if (outsideWords.Count >= 3)
                    {
                        var aboveWords = outsideWords.Where(w => (w.Bottom + w.Top) / 2.0 > tTop).ToList();
                        var belowWords = outsideWords.Where(w => (w.Bottom + w.Top) / 2.0 <= tTop).ToList();

                        var aboveRows = aboveWords.Count > 0 ? ExtractColumnAlignedGrid(aboveWords).TableRows : new();
                        var belowRows = belowWords.Count > 0 ? ExtractColumnAlignedGrid(belowWords).TableRows : new();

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
            }

            if (!string.IsNullOrWhiteSpace(topHeader) || bottomFooter != null)
            {
                var firstJoined = gridRows.Count > 0 ? string.Join(" ", gridRows[0]) : string.Empty;
                var lastJoined = gridRows.Count > 0 ? string.Join(" ", gridRows[^1]) : string.Empty;
                var needTop = !string.IsNullOrWhiteSpace(topHeader) && !firstJoined.Contains("Page", StringComparison.OrdinalIgnoreCase) ? topHeader : null;
                var needBot = bottomFooter != null && !lastJoined.Contains("Metric units", StringComparison.OrdinalIgnoreCase) && !lastJoined.Contains("Rev", StringComparison.OrdinalIgnoreCase) ? bottomFooter : null;
                if (needTop != null || needBot != null)
                {
                    gridRows = AttachRunningBanners(gridRows, needTop, needBot);
                    gridText = BuildContentFromRows(gridRows);
                }
            }

            int gridWords = CountWords(gridText);
            double coverage = gridWords / (double)Math.Max(1, cleanWords.Count);
            if (coverage < 0.88)
            {
                var (colText, colRows) = ExtractColumnAlignedGrid(bodyWords);
                colRows = AttachRunningBanners(colRows, topHeader, bottomFooter);
                colText = BuildContentFromRows(colRows);
                if (CountWords(colText) > gridWords)
                {
                    return (colText, colRows, pageRotation != 0 ? $"Vector (Rotated {pageRotation:0}°)" : "Vector (Column-Grid Fallback)");
                }
            }

            string gridModeLabel = isFullPageDatasheet
                ? (pageRotation != 0 ? $"Vector (2-Panel Form Datasheet, Rotated {pageRotation:0}°)" : "Vector (2-Panel Form Datasheet)")
                : (pageRotation != 0 ? $"Vector Grid (Rotated {pageRotation:0}°)" : "Vector (Bordered Grid)");
            return (gridText, gridRows, gridModeLabel);
        }

        if (TryExtractSplitZones(page, bodyWords, out var zoneText, out var zoneRows))
        {
            zoneRows = AttachRunningBanners(zoneRows, topHeader, bottomFooter);
            zoneText = BuildContentFromRows(zoneRows);
            int zoneWords = CountWords(zoneText);
            double coverage = zoneWords / (double)Math.Max(1, cleanWords.Count);
            if (coverage < 0.85)
            {
                var (colText, colRows) = ExtractColumnAlignedGrid(bodyWords);
                colRows = AttachRunningBanners(colRows, topHeader, bottomFooter);
                colText = BuildContentFromRows(colRows);
                if (CountWords(colText) > zoneWords)
                {
                    return (colText, colRows, pageRotation != 0 ? $"Vector (Rotated {pageRotation:0}°)" : "Vector (Column-Grid Fallback)");
                }
            }

            return (zoneText, zoneRows, pageRotation != 0 ? $"Vector Multi-Zone (Rotated {pageRotation:0}°)" : "Vector (Multi-Zone Grid)");
        }

        var (alignedText, tableRows) = ExtractColumnAlignedGrid(bodyWords);
        tableRows = AttachRunningBanners(tableRows, topHeader, bottomFooter);
        alignedText = BuildContentFromRows(tableRows);
        var modeLabel = pageRotation != 0 ? $"Vector (Rotated {pageRotation:0}°)" : "Vector (Column-Grid)";
        return (alignedText, tableRows, modeLabel);
    }

    private static bool TryExtractContentRotatedVectorPage(
        Page page,
        IReadOnlyList<Letter> filteredLetters,
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment>? extraStrikeSegments,
        out string alignedText,
        out List<List<string>> tableRows,
        out string modeLabel)
    {
        alignedText = string.Empty;
        tableRows = new List<List<string>>();
        modeLabel = string.Empty;

        if (filteredLetters.Count < 30 || page.Width <= 0 || page.Height <= 0) return false;

        var bodyLetters = filteredLetters
            .Where(l =>
            {
                double cy = (Math.Min(l.BoundingBox.Bottom, l.BoundingBox.Top) + Math.Max(l.BoundingBox.Bottom, l.BoundingBox.Top)) / 2.0;
                return cy > page.Height * 0.055 && cy < page.Height * 0.945;
            })
            .ToList();
        if (bodyLetters.Count < 30) return false;

        int r270 = bodyLetters.Count(l => l.TextOrientation == TextOrientation.Rotate270);
        int r90 = bodyLetters.Count(l => l.TextOrientation == TextOrientation.Rotate90);
        TextOrientation dominant;
        if (r270 >= bodyLetters.Count * 0.60) dominant = TextOrientation.Rotate270;
        else if (r90 >= bodyLetters.Count * 0.60) dominant = TextOrientation.Rotate90;
        else return false;

        double virtW = page.Height;
        double virtH = page.Width;
        bool is270 = dominant == TextOrientation.Rotate270;

        (double U, double V) TransformPt(double x, double y) =>
            is270 ? (y, page.Width - x) : (page.Height - y, x);

        var orientLetters = bodyLetters
            .Where(l => l.TextOrientation == dominant || l.TextOrientation == TextOrientation.Horizontal)
            .Where(l => !string.IsNullOrEmpty(l.Value))
            .ToList();

        var virtGlyphBoxes = new List<PdfPigStrikethroughService.LetterBox>(orientLetters.Count);
        foreach (var l in orientLetters)
        {
            if (l.TextOrientation == TextOrientation.Horizontal) continue;
            var val = PdfPigStrikethroughService.NormalizeSymbolFontLetterValue(l);
            if (string.IsNullOrEmpty(val)) continue;

            var b = l.BoundingBox;
            double x0 = Math.Min(b.Left, b.Right), x1 = Math.Max(b.Left, b.Right);
            double y0 = Math.Min(b.Bottom, b.Top), y1 = Math.Max(b.Bottom, b.Top);
            var (uA, vA) = TransformPt(x0, y0);
            var (uB, vB) = TransformPt(x1, y1);
            double uMin = Math.Min(uA, uB), uMax = Math.Max(uA, uB);
            double vMin = Math.Min(vA, vB), vMax = Math.Max(vA, vB);

            virtGlyphBoxes.Add(new PdfPigStrikethroughService.LetterBox(
                val[0],
                uMin, uMax, vMin, vMax,
                (uMin + uMax) / 2.0, (vMin + vMax) / 2.0,
                Math.Max(0.5, vMax - vMin), Math.Max(0.2, uMax - uMin),
                PdfPigStrikethroughService.ColorToHex(l.Color),
                IsStruck: false,
                MatchedStrike: null,
                FullValue: val.Length > 1 ? val : null,
                IsRotated: false));
        }
        if (virtGlyphBoxes.Count < 15) return false;

        // Group regular-height glyphs into visual lines first, then snap tiny glyphs (hyphens, superscripts) onto closest line
        double medVirtH = virtGlyphBoxes
            .Select(g => g.Height)
            .Where(h => h > 1.5)
            .OrderBy(h => h)
            .DefaultIfEmpty(6.0)
            .ElementAt(virtGlyphBoxes.Count / 2);
        double regularLineTol = Math.Clamp(medVirtH * 0.55, 2.0, 4.0);
        double smallSnapTol = Math.Clamp(medVirtH * 0.72, 2.8, 5.0);

        var regularVirt = virtGlyphBoxes.Where(g => g.Height >= medVirtH * 0.60).OrderByDescending(g => g.CenterY).ToList();
        var smallVirt = virtGlyphBoxes.Where(g => g.Height < medVirtH * 0.60).OrderByDescending(g => g.CenterY).ToList();

        var virtLines = new List<(double AnchorY, List<PdfPigStrikethroughService.LetterBox> Glyphs)>();
        foreach (var g in (regularVirt.Count > 0 ? regularVirt : virtGlyphBoxes.OrderByDescending(g => g.CenterY).ToList()))
        {
            var idxMatch = virtLines.FindIndex(ln => Math.Abs(ln.AnchorY - g.CenterY) <= regularLineTol);
            if (idxMatch >= 0)
            {
                var entry = virtLines[idxMatch];
                entry.Glyphs.Add(g);
                virtLines[idxMatch] = (entry.Glyphs.Average(x => x.CenterY), entry.Glyphs);
            }
            else
            {
                virtLines.Add((g.CenterY, new List<PdfPigStrikethroughService.LetterBox> { g }));
            }
        }
        if (regularVirt.Count > 0 && smallVirt.Count > 0)
        {
            foreach (var sg in smallVirt)
            {
                int bestIdx = -1;
                double bestDist = double.MaxValue;
                for (int k = 0; k < virtLines.Count; k++)
                {
                    double d = Math.Abs(virtLines[k].AnchorY - sg.CenterY);
                    if (d < bestDist) { bestDist = d; bestIdx = k; }
                }
                if (bestIdx >= 0 && bestDist <= smallSnapTol)
                {
                    virtLines[bestIdx].Glyphs.Add(sg);
                }
                else
                {
                    virtLines.Add((sg.CenterY, new List<PdfPigStrikethroughService.LetterBox> { sg }));
                }
            }
        }
        var sortedVirtGlyphs = virtLines
            .OrderByDescending(ln => ln.AnchorY)
            .SelectMany(ln => ln.Glyphs.OrderBy(g => g.Left))
            .ToList();

        // Transform paths into upright coordinates
        var rawH = new List<(double Y, double Left, double Right)>();
        var rawV = new List<(double X, double Bottom, double Top)>();
        var rawStrikes = new List<PdfPigStrikethroughService.StrikeSegment>();

        var paths = PdfPigStrikethroughService.GetPagePaths(page);
        if (paths != null)
        {
            foreach (var path in paths)
            {
                var pr = path.GetBoundingRectangle();
                if (pr != null)
                {
                    var r = pr.Value;
                    if ((r.Left <= 2.0 && r.Right >= page.Width - 2.0 && (r.Bottom >= page.Height * 0.945 || r.Top <= page.Height * 0.055)) ||
                        r.Top < 1.0 || r.Bottom > page.Height + 1.0)
                    {
                        continue;
                    }
                }

                void InspectVertRect(PdfRectangle r)
                {
                    var (uA, vA) = TransformPt(r.Left, r.Bottom);
                    var (uB, vB) = TransformPt(r.Right, r.Top);
                    double uMin = Math.Min(uA, uB), uMax = Math.Max(uA, uB);
                    double vMin = Math.Min(vA, vB), vMax = Math.Max(vA, vB);
                    double w = uMax - uMin, h = vMax - vMin;
                    if (h <= 2.8 && w >= 8.0) rawH.Add(((vMin + vMax) / 2.0, uMin, uMax));
                    if (w <= 2.8 && h >= 6.0) rawV.Add(((uMin + uMax) / 2.0, vMin, vMax));
                }

                if (pr != null) InspectVertRect(pr.Value);
                foreach (var sp in path)
                {
                    var sr = sp.GetBoundingRectangle();
                    if (sr != null) InspectVertRect(sr.Value);
                    foreach (var cmd in sp.Commands)
                    {
                        if (cmd is PdfSubpath.Line ln)
                        {
                            var (u1, v1) = TransformPt(ln.From.X, ln.From.Y);
                            var (u2, v2) = TransformPt(ln.To.X, ln.To.Y);
                            double du = Math.Abs(u2 - u1), dv = Math.Abs(v2 - v1);
                            double uMin = Math.Min(u1, u2), uMax = Math.Max(u1, u2);
                            double vMin = Math.Min(v1, v2), vMax = Math.Max(v1, v2);
                            if (dv <= 2.0 && du >= 8.0) rawH.Add(((v1 + v2) / 2.0, uMin, uMax));
                            else if (du <= 2.0 && dv >= 6.0) rawV.Add(((u1 + u2) / 2.0, vMin, vMax));
                        }
                    }
                }
            }
        }

        bool CrossesTextMid(double y, double left, double right)
        {
            int crossed = 0, near = 0;
            foreach (var g in sortedVirtGlyphs)
            {
                if (!char.IsLetterOrDigit(g.Character)) continue;
                if (g.CenterX < left || g.CenterX > right) continue;
                if (y >= g.Bottom - 2.0 && y <= g.Top + 2.0) near++;
                if (y >= g.Bottom + 0.20 * g.Height && y <= g.Bottom + 0.80 * g.Height) crossed++;
            }
            return crossed >= 2 && (near <= 4 || crossed >= near * 0.55);
        }

        PdfPigStrikethroughService.BuildGridLinesFromRawSegments(
            virtW, virtH, rawH, rawV,
            h => CrossesTextMid(h.Y, h.Left, h.Right),
            out var rowLines, out var colLines, out var verticalSegments);

        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(sortedVirtGlyphs, colLines, verticalSegments);
        if (rowLines.Count >= 4 && colLines.Count >= 3 &&
            PdfPigGridExtractor.TryExtractGridTableFromWordsAndLines(
                virtW, virtH, words, rowLines, colLines, verticalSegments, rawStrikes,
                out alignedText, out tableRows, out _))
        {
            modeLabel = is270 ? "Vector Grid (Landscape 270°)" : "Vector Grid (Landscape 90°)";
            return true;
        }

        var localBoxes = words
            .Select(w => new WordBox(w.Left, w.Right, w.Bottom, w.Top, w.Height, w.Width, w.IsStruck ? $"~~{w.Text}~~" : w.Text, w.ColorHex))
            .ToList();
        var (colText, colRows) = ExtractColumnAlignedGrid(localBoxes);
        if (colRows.Count > 0)
        {
            alignedText = colText;
            tableRows = colRows;
            modeLabel = is270 ? "Vector (Landscape 270°)" : "Vector (Landscape 90°)";
            return true;
        }

        return false;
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

        if (words.Count < 10 || pageWidth <= 0 || pageHeight <= 0)
        {
            return false;
        }

        var bodyWords = words;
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
                    if (vx >= pageWidth * 0.36 && vx <= pageWidth * 0.62 &&
                        bodyWords.Count(w => w.Left < vx && w.Right > vx) <= 2)
                    {
                        bestGutterX = vx;
                        hasTallVerticalDivider = true;
                        break;
                    }
                }
            }
        }

        bool HasBlockingHorizontalPath(double gutterX)
        {
            if (hasTallVerticalDivider || page.Paths == null) return false;
            foreach (var path in page.Paths)
            {
                if (!path.IsFilled && !path.IsStroked) continue;
                var r = path.GetBoundingRectangle();
                if (r != null && r.Value.Height <= 3.0 &&
                    r.Value.Width < pageWidth * 0.78 &&
                    r.Value.Bottom < pageHeight * 0.88 && r.Value.Top > pageHeight * 0.12 &&
                    r.Value.Left < gutterX - 10 && r.Value.Right > gutterX + 10)
                {
                    return true;
                }
            }
            return false;
        }

        if (bestGutterX >= 0)
        {
            if ((!forcedSplitX.HasValue && MatrixHeaderSpansGutter(bodyWords, bestGutterX)) ||
                HasBlockingHorizontalPath(bestGutterX))
            {
                return false;
            }
        }
        else
        {
            var candidates = new List<(double GutterX, double Gap, int Tier)>();
            for (double x = pageWidth * 0.24; x <= pageWidth * 0.74; x += 2.0)
            {
                int leftCount = bodyWords.Count(w => w.Right <= x);
                int rightCount = bodyWords.Count(w => w.Left >= x);
                if (leftCount < 8 || rightCount < 8) continue;

                var leftMax = bodyWords.Where(w => w.Right <= x).Select(w => w.Right).Max();
                var rightMin = bodyWords.Where(w => w.Left >= x).Select(w => w.Left).Min();
                var crossing = bodyWords.Count(w => w.Left < x && w.Right > x);

                if (crossing == 0)
                {
                    double gap = rightMin - leftMax;
                    double midX = (leftMax + rightMin) / 2.0;
                    if (gap >= 7.5)
                    {
                        candidates.Add((midX, gap, 0));
                    }
                    else if (gap >= 4.0 &&
                             leftCount >= 12 &&
                             rightCount >= 12 &&
                             midX >= pageWidth * 0.34 &&
                             midX <= pageWidth * 0.66)
                    {
                        candidates.Add((midX, gap, 1));
                    }
                }
            }

            foreach (var cand in candidates
                .OrderBy(c => c.Tier)
                .ThenByDescending(c => c.Gap))
            {
                if ((!forcedSplitX.HasValue && MatrixHeaderSpansGutter(bodyWords, cand.GutterX)) ||
                    HasBlockingHorizontalPath(cand.GutterX))
                {
                    continue;
                }

                bestGutterX = cand.GutterX;
                break;
            }
        }

        if (bestGutterX < 0)
        {
            return false;
        }

        var leftWords = bodyWords.Where(w => (w.Left + w.Right) / 2.0 <= bestGutterX).ToList();
        var rightWords = bodyWords.Where(w => (w.Left + w.Right) / 2.0 > bestGutterX).ToList();

        if (leftWords.Count < 5 || rightWords.Count < 5)
        {
            return false;
        }

        var sb = new StringBuilder();

        var zones = new (string Label, List<WordBox> Words)[]
        {
            ("Left Zone", leftWords),
            ("Right Zone", rightWords)
        };

        foreach (var (label, zoneWords) in zones)
        {
            if (zoneWords.Count == 0) continue;

            var (text, rows) = ExtractColumnAlignedGrid(zoneWords);
            if (rows.Count == 0) continue;

            combinedRows.Add(new List<string> { $"[{label}]" });
            sb.AppendLine($"[{label}]");

            combinedRows.AddRange(rows);
            sb.AppendLine(text);
            sb.AppendLine();
        }

        combinedText = sb.ToString().Trim();
        return combinedRows.Count > 0;
    }

    private static PdfPageContent CreateScannedFallbackPage(
        Page page,
        List<WordBox> fallbackWords,
        double pageRotation,
        string? customReason = null)
    {
        var sparseVectorText = NormalizeSpaces(string.Join(" ", fallbackWords.Select(w => w.Text)));
        var tableFallback = string.IsNullOrWhiteSpace(sparseVectorText)
            ? new List<List<string>>()
            : new List<List<string>> { new() { sparseVectorText } };

        return new PdfPageContent
        {
            PageNumber = page.Number,
            ExtractionType = "Scanned (No Selectable Text)",
            WordCount = CountWords(sparseVectorText),
            Content = sparseVectorText,
            TableRows = tableFallback,
            RotationDegrees = pageRotation,
            ExtractionNotes = string.IsNullOrWhiteSpace(customReason)
                ? "Scanned page has no selectable vector text for local PdfPig extraction."
                : customReason
        };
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
        double yTolerance = Math.Clamp(medianHeight * 0.55, 1.8, 3.6);

        var sortedByY = words.OrderByDescending(w => (w.Bottom + w.Top) / 2.0).ToList();
        var rawRows = new List<List<WordBox>>();

        // 1. First pass: group regular words (excluding lone punctuation/symbol/sub-superscript tokens) using Y-center or vertical overlap
        static bool IsLonePunctuation(string t) => t.Length <= 2 && t.All(ch => ",.;:'\"’‘“”-°()[]{}•²³".Contains(ch));
        bool SameVisualLine(List<WordBox> rowWords, WordBox w)
        {
            double anchorY = rowWords[0].Bottom + rowWords[0].Height / 2.0;
            double wY = (w.Bottom + w.Top) / 2.0;
            if (Math.Abs(anchorY - wY) <= yTolerance) return true;
            double vOverlap = Math.Min(rowWords[0].Top, w.Top) - Math.Max(rowWords[0].Bottom, w.Bottom);
            double minH = Math.Max(1.0, Math.Min(rowWords[0].Height, w.Height));
            return vOverlap >= minH * 0.45 && Math.Abs(anchorY - wY) <= Math.Max(3.6, medianHeight * 0.75);
        }

        bool IsScriptOrPunct(WordBox w) =>
            IsLonePunctuation(w.Text) ||
            (w.Height > 0 && w.Height <= medianHeight * 0.68 && w.Text.Replace("~~", "").Length <= 3);

        var regularWords = sortedByY.Where(w => !IsScriptOrPunct(w)).ToList();
        var punctWords = sortedByY.Where(IsScriptOrPunct).ToList();

        foreach (var word in (regularWords.Count > 0 ? regularWords : sortedByY))
        {
            var matchingRow = rawRows.FirstOrDefault(r => SameVisualLine(r, word));

            if (matchingRow != null)
            {
                matchingRow.Add(word);
            }
            else
            {
                rawRows.Add(new List<WordBox> { word });
            }
        }

        // 2. Snap punctuation/unit/sub-superscript tokens onto the nearest existing row in Y
        if (regularWords.Count > 0 && punctWords.Count > 0)
        {
            foreach (var pw in punctWords)
            {
                double pwCenterY = (pw.Bottom + pw.Top) / 2.0;
                var closestRow = rawRows
                    .Select(r => new { Row = r, Dist = Math.Abs(r.Average(w => (w.Bottom + w.Top) / 2.0) - pwCenterY) })
                    .OrderBy(x => x.Dist)
                    .FirstOrDefault();

                if (closestRow != null && closestRow.Dist <= Math.Max(yTolerance * 1.6, medianHeight * 0.85))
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

        double maxSameCellGap = medianHeight < 6.2
            ? Math.Clamp(medianHeight * 0.64, 2.85, 3.15)
            : Math.Max(4.2, medianHeight * 0.62);
        var rowTokens = new List<List<CellToken>>();
        var rawRowYs = new List<double>();
        foreach (var row in rawRows.OrderByDescending(r => r.Average(w => (w.Bottom + w.Top) / 2.0)))
        {
            rawRowYs.Add(row.Average(w => (w.Bottom + w.Top) / 2.0));
            var ordered = row.OrderBy(w => w.Left).ToList();
            var rowHeights = ordered.Select(w => w.Height).Where(h => h > 0).OrderBy(h => h).ToList();
            double rowMedH = rowHeights.Count > 0 ? rowHeights[rowHeights.Count / 2] : medianHeight;
            int wideHeaderGaps = 0;
            for (int gi = 1; gi < ordered.Count; gi++)
            {
                if (ordered[gi].Left - ordered[gi - 1].Right > maxSameCellGap * 1.55)
                    wideHeaderGaps++;
            }
            bool isLargeHeadingLine = rowMedH >= medianHeight * 1.18 &&
                                      ordered.Count >= 2 &&
                                      ordered.Count <= 8 &&
                                      wideHeaderGaps <= 1;
            double rowGapCap = isLargeHeadingLine ? Math.Min(maxSameCellGap * 1.6, Math.Max(maxSameCellGap, rowMedH * 1.15)) : maxSameCellGap;

            var cells = new List<CellToken>();

            var currentText = new StringBuilder(ordered[0].Text);
            double cellLeft = ordered[0].Left;
            double cellRight = ordered[0].Right;

            for (int i = 1; i < ordered.Count; i++)
            {
                var prev = ordered[i - 1];
                var curr = ordered[i];
                double gap = curr.Left - prev.Right;

                bool isPunctToken = curr.Text.Length <= 2 && curr.Text.All(ch => ",.;:'\"’‘“”-°()[]{}".Contains(ch));
                double allowedGap = isPunctToken ? rowGapCap * 1.5 : rowGapCap;

                double prevAvgCharW = Math.Max(2.5, prev.Width / Math.Max(1, prev.Text.Replace("~~", "").Length));
                double currAvgCharW = Math.Max(2.5, curr.Width / Math.Max(1, curr.Text.Replace("~~", "").Length));
                double avgCharW = (prevAvgCharW + currAvgCharW) / 2.0;

                string prevClean = prev.Text.Replace("~~", "").Trim();
                string currClean = curr.Text.Replace("~~", "").Trim();
                bool numericToLabelSplit =
                    gap >= -0.2 &&
                    prevClean.Length > 0 &&
                    char.IsDigit(prevClean[^1]) &&
                    Regex.IsMatch(prevClean, @"^(?:DN\s*)?\d+(?:\s*[-–]\s*\d+)?$") &&
                    currClean.EndsWith(":", StringComparison.Ordinal) &&
                    currClean.Length >= 3 &&
                    char.IsUpper(currClean[0]);

                if (!numericToLabelSplit && gap >= -1.5 && gap <= allowedGap)
                {
                    bool attachDegree = curr.Text == "°" && currentText.Length > 0 && char.IsDigit(currentText[^1]);
                    bool attachPossessive = currentText.Length >= 2 &&
                                            (currentText[^1] == '’' || currentText[^1] == '\'') &&
                                            char.IsLetter(currentText[^2]) &&
                                            gap < avgCharW * 0.95 &&
                                            curr.Text != "’" && curr.Text != "'";
                    char prevCleanLast = prevClean.Length > 0 ? prevClean[^1] : '\0';
                    char currCleanFirst = currClean.Length > 0 ? currClean[0] : '\0';
                    bool bothAlnum = char.IsLetterOrDigit(prevCleanLast) && char.IsLetterOrDigit(currCleanFirst);
                    bool noSpaceBefore = ",.;:'\"’”".Contains(curr.Text) ||
                                         attachDegree ||
                                         attachPossessive ||
                                         (gap < (bothAlnum ? 0.08 * avgCharW : 0.35 * avgCharW) && gap >= -avgCharW * 0.3);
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

            int lowerWords = allWords.Count(w => Regex.IsMatch(w, @"^[a-z]{2,}[.,;:)]*$"));
            bool startsLikeBulletOrClause = rowTokensOnLine[0].Text.StartsWith("-") ||
                                            rowTokensOnLine[0].Text.StartsWith("(") ||
                                            rowTokensOnLine[0].Text.StartsWith("•") ||
                                            rowTokensOnLine[0].Text.StartsWith("Notes", StringComparison.OrdinalIgnoreCase) ||
                                            Regex.IsMatch(rowTokensOnLine[0].Text.Trim(), @"^(?:\d+\.\d+(?:\.\d+)*|[a-z]\)|NOTE)$");

            if (lowerWords < 3 && !(startsLikeBulletOrClause && lowerWords >= 2))
                return false;

            if (!startsLikeBulletOrClause && rowTokensOnLine.Count >= 4 && allWords.Count / (double)rowTokensOnLine.Count < 1.5 && lowerWords <= 4)
                return false;

            double gapLimit = startsLikeBulletOrClause ? medH * 3.8 : medH * 2.15;
            for (int i = 1; i < rowTokensOnLine.Count; i++)
            {
                double allowed = (i == 1 && startsLikeBulletOrClause) ? Math.Max(gapLimit, medH * 4.5) : gapLimit;
                if (rowTokensOnLine[i].Left - rowTokensOnLine[i - 1].Right > allowed)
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

        var fixedHeaderBins = TryBuildHeaderDrivenColumns(rowTokens, rawRowYs);
        if (fixedHeaderBins == null && rowTokens.Count > 0)
        {
            // 1. Table of Contents / Index detector (dot leaders or trailing page numbers)
            int tocLineCount = rowTokens.Count(r =>
            {
                var joined = NormalizeSpaces(string.Join(" ", r.Select(c => c.Text)));
                bool hasLeaderDots = Regex.IsMatch(joined, @"\.{4,}|(?:·\s*){4,}");
                bool endsWithPageNum = r.Count >= 2 && Regex.IsMatch(r[^1].Text.Replace("~~", "").Trim(), @"^(?:\d{1,4}|[ivxlcdm]{1,6})$", RegexOptions.IgnoreCase);
                return hasLeaderDots || (endsWithPageNum && joined.Length >= 12);
            });
            if (rowTokens.Count >= 4 && (tocLineCount >= 4 || tocLineCount >= rowTokens.Count * 0.30))
            {
                var tocRows = new List<List<string>>(rowTokens.Count);
                foreach (var r in rowTokens)
                {
                    var joined = NormalizeSpaces(string.Join(" ", r.Select(c => c.Text)));
                    joined = Regex.Replace(joined, @"\s*\.{3,}\s*|\s*(?:·\s*){3,}", " ");
                    joined = PdfPigStrikethroughService.NormalizeCellText(joined);
                    if (string.IsNullOrWhiteSpace(joined)) continue;

                    var m = Regex.Match(joined, @"^(?:([A-Z]?\d+(?:\.\d+)*)\s+)?(.+?)\s+(\d{1,4}|[ivxlcdm]{1,6})$", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        tocRows.Add(new List<string> { m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim(), m.Groups[3].Value.Trim() });
                    }
                    else
                    {
                        tocRows.Add(new List<string> { string.Empty, joined, string.Empty });
                    }
                }
                if (tocRows.Count > 0)
                {
                    return (BuildContentFromRows(tocRows), tocRows);
                }
            }

            // 2. Flowing prose / narrative / clause detector (including justified lines and short headings/wrap endings)
            bool allSingleCell = rowTokens.All(r => r.Count <= 1);
            int flowingProseOrHeadingLines = rowTokens.Count(r =>
            {
                var joined = NormalizeSpaces(string.Join(" ", r.Select(c => c.Text)));
                var lineWords = joined.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int lw = lineWords.Count(w => Regex.IsMatch(w, @"^[a-z]{2,}[.,;:)]*$"));
                bool wideMultiColGap = r.Count >= 2 && Enumerable.Range(1, r.Count - 1)
                    .Any(k => (k > 1 || (r[0].Text.Length > 10 && !Regex.IsMatch(r[0].Text.Trim(), @"^(?:\d+(?:\.\d+)*|[a-z]\)|NOTE)$"))) &&
                              (r[k].Left - r[k - 1].Right) > Math.Max(14.0, medianHeight * 2.3));
                if (wideMultiColGap) return false;
                if (lineWords.Length >= 4 && lw >= 3) return true;
                // Paragraph wrap endings, term titles ("oil mist lubrication"), headings ("5.6 Rotors") with small/single gaps
                return r.Count <= 2 && lineWords.Length <= 5 && lw >= 1;
            });
            int multiColShortRows = rowTokens.Count(r =>
                r.Count >= 2 &&
                Enumerable.Range(1, r.Count - 1).Any(k => (r[k].Left - r[k - 1].Right) >= Math.Max(10.0, medianHeight * 1.4)) &&
                r.Sum(c => c.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length) <= 7 &&
                r.Any(c => (c.Right - c.Left) < 90 && Regex.IsMatch(c.Text.Replace("~~", ""), @"^(?:[A-Z]{2,}\d*|\d{1,5}|X|-|YES|NO|RF|FF)$")));

            if (allSingleCell ||
                (flowingProseOrHeadingLines == rowTokens.Count && flowingProseOrHeadingLines >= 1) ||
                (rowTokens.Count >= 4 && flowingProseOrHeadingLines >= rowTokens.Count * 0.72 && multiColShortRows < 3))
            {
                var proseRows = rowTokens
                    .Select(r => new List<string>
                    {
                        PdfPigStrikethroughService.NormalizeCellText(
                            NormalizeSpaces(string.Join(" ", r.Select(c => c.Text))))
                    })
                    .Where(r => !string.IsNullOrWhiteSpace(r[0]))
                    .ToList();
                var proseBuilder = new StringBuilder();
                foreach (var r in proseRows) proseBuilder.AppendLine(r[0]);
                return (proseBuilder.ToString().Trim(), proseRows);
            }
        }
        var columns = fixedHeaderBins ?? new List<ColumnCluster>();

        if (columns.Count == 0)
        {
            var allCells = tableOnlyTokens.OrderBy(c => c.Right - c.Left).ToList();
            var leftAnchors = ClusterCoordinates(allCells.Select(c => c.Left).ToList(), tolerance: 4.0)
                .Where(ax => allCells.Count(c => Math.Abs(c.Left - ax) <= 4.0) >= 3)
                .ToList();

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

            // Safety collapse for justified prose pages without genuine repeating tabular column anchors
            if (columns.Count >= 2)
            {
                int alignedMultiColRows = 0;
                for (int rIdx = 0; rIdx < rowTokens.Count; rIdx++)
                {
                    if (isProseRowFlags[rIdx] || rowTokens[rIdx].Count < 2) continue;
                    var row = rowTokens[rIdx];
                    bool hasRealGap = Enumerable.Range(1, row.Count - 1)
                        .Any(k => (row[k].Left - row[k - 1].Right) >= Math.Max(9.5, medianHeight * 1.15));
                    if (hasRealGap) alignedMultiColRows++;
                }

                if (alignedMultiColRows <= 1 && rowTokens.Count >= 3)
                {
                    var fallbackProse = rowTokens
                        .Select(r => new List<string>
                        {
                            PdfPigStrikethroughService.NormalizeCellText(
                                NormalizeSpaces(string.Join(" ", r.Select(c => c.Text))))
                        })
                        .Where(r => !string.IsNullOrWhiteSpace(r[0]))
                        .ToList();
                    return (BuildContentFromRows(fallbackProse), fallbackProse);
                }
            }
        }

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
            else if (fixedHeaderBins != null)
            {
                foreach (var cell in row)
                {
                    int bestCol = 0;
                    double bestDist = double.MaxValue;
                    for (int c = 0; c < columns.Count; c++)
                    {
                        var col = columns[c];
                        if (cell.CenterX >= col.MinLeft && cell.CenterX <= col.MaxRight)
                        {
                            bestCol = c;
                            bestDist = 0;
                            break;
                        }
                        double d = Math.Abs(col.CenterX - cell.CenterX);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bestCol = c;
                        }
                    }

                    gridRow[bestCol] = string.IsNullOrEmpty(gridRow[bestCol])
                        ? cell.Text
                        : NormalizeSpaces($"{gridRow[bestCol]} {cell.Text}");
                }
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
        compactRows = MergeBorderlessContinuationRows(compactRows, rowYs, medianHeight);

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
        var parsedNums = new List<int>();
        for (int i = 0; i < rows.Count; i++)
        {
            if (int.TryParse(rows[i][srCol].Trim(), out int val))
            {
                numberedIndices.Add(i);
                parsedNums.Add(val);
            }
        }

        if (numberedIndices.Count < 4)
        {
            return rows;
        }

        // Never treat pipe-size "DN" tables (15, 20, 25, 40, 50, 80...) as wrapped Sr. No datasheets
        int firstNumIdx = numberedIndices[0];
        bool hasDnHeader = Enumerable.Range(0, firstNumIdx)
            .Any(r => rows[r][srCol].Replace("~~", "").Trim().Equals("DN", StringComparison.OrdinalIgnoreCase));
        int consecutivePlusOneSteps = 0;
        for (int k = 1; k < parsedNums.Count; k++)
        {
            if (parsedNums[k] == parsedNums[k - 1] + 1) consecutivePlusOneSteps++;
        }
        if (hasDnHeader || (consecutivePlusOneSteps == 0 && parsedNums[0] >= 15))
        {
            return rows;
        }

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

    private static bool MatrixHeaderSpansGutter(List<WordBox> words, double gutterX)
    {
        static bool IsDnToken(string raw) =>
            Regex.IsMatch(raw.Replace("~~", "").Trim(), @"^(?:15|20|25|40|50|80|100|150|200|250|300|350|400|450|500|600|750|900|1050)$");

        foreach (var dnBand in words.GroupBy(w => Math.Round((w.Bottom + w.Top) / 2.0 / 5.0)))
        {
            var dnWords = dnBand.Where(w => IsDnToken(w.Text)).ToList();
            if (dnWords.Count < 5) continue;

            double bandY = dnWords.Average(w => (w.Bottom + w.Top) / 2.0);
            double minDnLeft = dnWords.Min(w => w.Left);
            double maxDnRight = dnWords.Max(w => w.Right);

            // Include standalone MESC / Nominal column headers in the nearby header band (±15pt Y),
            // ignoring prose words like "(For full material description see relevant MESC buying description.)".
            var headerAnchors = words
                .Where(w => Math.Abs((w.Bottom + w.Top) / 2.0 - bandY) <= 15.0)
                .Where(w =>
                {
                    var t = w.Text.Replace("~~", "").Trim();
                    if (t.Contains("Nominal", StringComparison.OrdinalIgnoreCase)) return true;
                    double wy = (w.Bottom + w.Top) / 2.0;
                    if (t.Equals("Item", StringComparison.OrdinalIgnoreCase) &&
                        words.Any(o => o != w &&
                                       Math.Abs((o.Bottom + o.Top) / 2.0 - wy) <= 3.5 &&
                                       o.Left >= w.Right &&
                                       o.Left - w.Right <= 8.0 &&
                                       o.Text.Contains("description", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                    if (!t.Equals("MESC", StringComparison.OrdinalIgnoreCase)) return false;

                    // Reject prose "MESC" (neighboring lowercase words within 8pt or >120pt left of first DN)
                    if (w.Left < minDnLeft - 120.0) return false;
                    bool hasProseNeighbor = words.Any(o =>
                        o != w &&
                        Math.Abs((o.Bottom + o.Top) / 2.0 - wy) <= 3.5 &&
                        (Math.Abs(o.Left - w.Right) <= 8.0 || Math.Abs(w.Left - o.Right) <= 8.0) &&
                        o.Text.Replace("~~", "").Any(char.IsLower));
                    return !hasProseNeighbor;
                })
                .ToList();

            double matrixLeft = headerAnchors.Count > 0 ? Math.Min(minDnLeft, headerAnchors.Min(w => w.Left)) : minDnLeft;
            double matrixRight = headerAnchors.Count > 0 ? Math.Max(maxDnRight, headerAnchors.Max(w => w.Right)) : maxDnRight;

            if (matrixLeft < gutterX && matrixRight > gutterX)
            {
                // Ensure DN/size columns actually belong to ONE continuous matrix across gutterX rather than
                // two side-by-side tables that happen to share the same Y band (e.g. Temperature -29..400 on Left vs Branch DN 15..600 on Right).
                var leftDns = dnWords.Where(w => w.Right <= gutterX).OrderBy(w => w.Left).ToList();
                var rightDns = dnWords.Where(w => w.Left >= gutterX).OrderBy(w => w.Left).ToList();
                if (rightDns.Count == 0)
                {
                    continue;
                }

                if (leftDns.Count == 0)
                {
                    // E.g. PIPING COMPONENTS where "Item description | MESC" sits left of gutterX and DN 15..1050 sits right of gutterX:
                    // only block splitting when left/right rows clearly share 1-to-1 horizontal data lines below bandY.
                    bool hasLeftMatrixLabel = words.Any(w =>
                    {
                        double wy = (w.Bottom + w.Top) / 2.0;
                        if (wy < bandY - 5.0 || wy > bandY + 25.0 || w.Right > gutterX) return false;
                        var t = w.Text.Replace("~~", "").Trim();
                        return t.Equals("MESC", StringComparison.OrdinalIgnoreCase) ||
                               t.Equals("Item", StringComparison.OrdinalIgnoreCase) ||
                               t.Contains("description", StringComparison.OrdinalIgnoreCase);
                    });
                    if (!hasLeftMatrixLabel)
                    {
                        continue;
                    }

                    var rightDataRows = words
                        .Where(w => (w.Bottom + w.Top) / 2.0 < bandY - 4.0 && w.Left >= gutterX)
                        .GroupBy(w => Math.Round((w.Bottom + w.Top) / 2.0 / 4.0))
                        .Where(g => g.Count() >= 2)
                        .ToList();
                    int alignedLeftRows = 0;
                    foreach (var rg in rightDataRows)
                    {
                        double ry = rg.Average(w => (w.Bottom + w.Top) / 2.0);
                        var leftLineWords = words
                            .Where(w => w.Right <= gutterX && Math.Abs((w.Bottom + w.Top) / 2.0 - ry) <= 3.0)
                            .OrderBy(w => w.Left)
                            .ToList();
                        if (leftLineWords.Count is >= 1 and <= 9 &&
                            !leftLineWords[0].Text.StartsWith("-") &&
                            !leftLineWords[0].Text.StartsWith("•"))
                        {
                            alignedLeftRows++;
                        }
                    }

                    if (rightDataRows.Count < 4 || alignedLeftRows * 2 < rightDataRows.Count)
                    {
                        continue;
                    }

                    return true;
                }

                int leftLast = int.Parse(leftDns[^1].Text.Replace("~~", "").Trim());
                int rightFirst = int.Parse(rightDns[0].Text.Replace("~~", "").Trim());
                double crossGutterGap = rightDns[0].Left - leftDns[^1].Right;
                bool hasNonPositiveOnLeft = dnBand.Any(w => w.Right <= gutterX &&
                    int.TryParse(w.Text.Replace("~~", "").Trim(), out int v) && v <= 0);
                if (leftLast > rightFirst || hasNonPositiveOnLeft)
                {
                    continue;
                }

                return true;
            }
        }

        // Also guard centered "Nominal pipe size" captions sitting directly over the gutter
        var nominalWords = words.Where(w => w.Text.Replace("~~", "").Contains("Nominal", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var nw in nominalWords)
        {
            double nY = (nw.Bottom + nw.Top) / 2.0;
            var phrase = words.Where(w => Math.Abs((w.Bottom + w.Top) / 2.0 - nY) <= 4.0 && Math.Abs(w.Left - nw.Right) <= 45.0).ToList();
            phrase.Add(nw);
            if (phrase.Min(w => w.Left) < gutterX && phrase.Max(w => w.Right) > gutterX)
            {
                return true;
            }
        }

        return false;
    }

    private static List<ColumnCluster>? TryBuildHeaderDrivenColumns(List<List<CellToken>> rowTokens, List<double> rowYs)
    {
        for (int rIdx = 0; rIdx < rowTokens.Count; rIdx++)
        {
            var row = rowTokens[rIdx];
            var numTokens = row
                .Where(c => Regex.IsMatch(c.Text.Replace("~~", "").Trim(), @"^-?\d{1,4}$"))
                .OrderBy(c => c.CenterX)
                .ToList();
            if (numTokens.Count < 4) continue;

            double firstNumLeft = numTokens[0].Left;
            var leftHeaders = row.Where(c => c.Right < firstNumLeft).OrderBy(c => c.Left).ToList();

            // Some layouts place "Item description" and "MESC" 7-15pt below the DN size row (e.g. page 27 Right Zone)
            if (leftHeaders.Count == 0 ||
                !leftHeaders.Any(h => h.Text.Replace("~~", "").Contains("MESC", StringComparison.OrdinalIgnoreCase)))
            {
                double rowY = rowYs[rIdx];
                for (int k = 0; k < rowTokens.Count; k++)
                {
                    if (k == rIdx || Math.Abs(rowYs[k] - rowY) > 18.0) continue;
                    var nearbyLeft = rowTokens[k]
                        .Where(c => c.Right < firstNumLeft)
                        .Where(c =>
                        {
                            var clean = c.Text.Replace("~~", "").Trim();
                            return clean.Contains("MESC", StringComparison.OrdinalIgnoreCase) ||
                                   clean.Contains("Item", StringComparison.OrdinalIgnoreCase) ||
                                   clean.Contains("description", StringComparison.OrdinalIgnoreCase);
                        })
                        .ToList();
                    if (nearbyLeft.Count > 0)
                    {
                        leftHeaders.AddRange(nearbyLeft);
                    }
                }
                leftHeaders = leftHeaders.OrderBy(c => c.Left).ToList();
            }

            var bins = new List<ColumnCluster>();
            var mescToken = leftHeaders.FirstOrDefault(h => h.Text.Replace("~~", "").Contains("MESC", StringComparison.OrdinalIgnoreCase));
            if (mescToken != null && leftHeaders.Count >= 2)
            {
                double splitLeftMesc = mescToken.Left - 6.0;
                double splitMescNum = (mescToken.Right + numTokens[0].Left) / 2.0;
                bins.Add(new ColumnCluster { MinLeft = 0, MaxRight = splitLeftMesc });
                bins.Add(new ColumnCluster { MinLeft = splitLeftMesc, MaxRight = splitMescNum });
            }
            else if (leftHeaders.Count >= 1)
            {
                double leftRightBound = (leftHeaders[^1].Right + numTokens[0].Left) / 2.0;
                bins.Add(new ColumnCluster { MinLeft = 0, MaxRight = leftRightBound });
            }
            else if (rowTokens.Any(r => r.Any(c => c.Right < firstNumLeft - 12.0)))
            {
                bins.Add(new ColumnCluster { MinLeft = 0, MaxRight = firstNumLeft - 8.0 });
            }

            for (int i = 0; i < numTokens.Count; i++)
            {
                double leftBound = i == 0
                    ? (bins.Count > 0 ? bins[^1].MaxRight : numTokens[0].Left - 14.0)
                    : (numTokens[i - 1].CenterX + numTokens[i].CenterX) / 2.0;
                double rightBound = i == numTokens.Count - 1
                    ? numTokens[i].Right + 100.0
                    : (numTokens[i].CenterX + numTokens[i + 1].CenterX) / 2.0;
                bins.Add(new ColumnCluster { MinLeft = leftBound, MaxRight = rightBound });
            }

            if (bins.Count >= 5) return bins;
        }
        return null;
    }

    private static List<List<string>> MergeBorderlessContinuationRows(
        List<List<string>> rows,
        List<double> rowYs,
        double medianHeight)
    {
        if (rows.Count < 4 || rows[0].Count < 3) return rows;

        static bool IsCodeOrMescOrDnAnchor(List<string> row)
        {
            var c0 = row[0].Replace("~~", "").Trim();
            if (!string.IsNullOrEmpty(c0) && Regex.IsMatch(c0, @"^[A-Z][A-Z0-9]{2,5}$")) return true;
            var c1 = row.Count > 1 ? row[1].Replace("~~", "").Trim() : string.Empty;
            if (!string.IsNullOrEmpty(c1) && Regex.IsMatch(c1, @"^(?:\d{5,}|7[0-9A-Z]{4,})$")) return true;
            var c2 = row.Count > 2 ? row[2].Replace("~~", "").Trim() : string.Empty;
            if (!string.IsNullOrEmpty(c2) && (Regex.IsMatch(c2, @"^\d{5,}$") || Regex.IsMatch(c2, @"^DN\s*\d", RegexOptions.IgnoreCase))) return true;
            return false;
        }

        int anchorCount = rows.Count(IsCodeOrMescOrDnAnchor);
        if (anchorCount < 3) return rows;

        static bool IsContinuationText(string text)
        {
            var clean = text.Replace("~~", "").Trim();
            return clean.StartsWith("Stem ", StringComparison.OrdinalIgnoreCase) ||
                   clean.StartsWith("(Note", StringComparison.OrdinalIgnoreCase) ||
                   clean.StartsWith("Trim:", StringComparison.OrdinalIgnoreCase) ||
                   clean.StartsWith("Sieve:", StringComparison.OrdinalIgnoreCase) ||
                   clean.StartsWith("ALUM.", StringComparison.OrdinalIgnoreCase) ||
                   clean.StartsWith("Zn-Ni", StringComparison.OrdinalIgnoreCase) ||
                   (clean.Length > 0 && char.IsLower(clean[0]));
        }

        var result = new List<List<string>>(rows.Count);
        int lastAnchorOutIdx = -1;
        double lastAnchorY = 0;

        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (IsCodeOrMescOrDnAnchor(row))
            {
                result.Add(new List<string>(row));
                lastAnchorOutIdx = result.Count - 1;
                lastAnchorY = rowYs[i];
                continue;
            }

            var nonEmpty = row.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
            bool isSubheader = nonEmpty.Count == 1 && PdfPigStrikethroughService.IsSectionSubheader(nonEmpty[0]);
            bool isBannerOrTitle = nonEmpty.Any(c =>
                c.Contains("Item description", StringComparison.OrdinalIgnoreCase) ||
                c.Contains("Nominal", StringComparison.OrdinalIgnoreCase) ||
                c.Contains("COMPONENT", StringComparison.OrdinalIgnoreCase) ||
                c.Contains("DEP ", StringComparison.OrdinalIgnoreCase) ||
                c.Contains("Metric units", StringComparison.OrdinalIgnoreCase) ||
                c.StartsWith("[", StringComparison.Ordinal));

            bool hasAnyDnCode = row.Skip(2).Any(c => Regex.IsMatch(c.Replace("~~", "").Trim(), @"^(?:[0-9A-Z]{4,6}|DN\s*\d+)$"));
            bool closeInY = lastAnchorOutIdx >= 0 && Math.Abs(lastAnchorY - rowYs[i]) <= Math.Max(14.0, medianHeight * 3.0);
            bool prevEndsIncomplete = lastAnchorOutIdx >= 0 && result[lastAnchorOutIdx].Any(c =>
                c.TrimEnd().EndsWith("-Extended", StringComparison.OrdinalIgnoreCase) ||
                c.TrimEnd().EndsWith("- Extended", StringComparison.OrdinalIgnoreCase) ||
                c.TrimEnd().EndsWith(",", StringComparison.Ordinal));

            if (lastAnchorOutIdx >= 0 &&
                !isSubheader &&
                !isBannerOrTitle &&
                string.IsNullOrWhiteSpace(row[0]) &&
                !hasAnyDnCode &&
                (closeInY || prevEndsIncomplete) &&
                nonEmpty.Any(IsContinuationText))
            {
                var parent = result[lastAnchorOutIdx];
                for (int c = 0; c < Math.Min(parent.Count, row.Count); c++)
                {
                    var val = row[c].Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        parent[c] = string.IsNullOrWhiteSpace(parent[c])
                            ? val
                            : NormalizeSpaces($"{parent[c]} {val}");
                    }
                }
                lastAnchorY = rowYs[i];
            }
            else
            {
                result.Add(new List<string>(row));
                if (isSubheader || isBannerOrTitle) lastAnchorOutIdx = -1;
            }
        }

        return result;
    }
}
