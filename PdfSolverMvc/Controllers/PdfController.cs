using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PDFtoImage;
using PdfSolverMvc.Data;
using PdfSolverMvc.Models;
using PdfSolverMvc.Models.ViewModels;
using PdfSolverMvc.Services;
using SkiaSharp;

namespace PdfSolverMvc.Controllers;

public class PdfController : Controller
{
    private readonly AppDbContext _db;
    private readonly IPdfExtractionService _extractionService;
    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _configuration;
    private readonly ExtractionProgressTracker _progressTracker;
    private readonly ExcelExportService _excelExportService;
    private readonly ExportService _exportService;
    private readonly IGeminiService? _geminiService;
    private readonly CorrectionMemoryService? _correctionMemory;
    private readonly VendorTemplateService? _vendorTemplate;
    private readonly ToolRoutingRuleService? _toolRules;
    private readonly AiRuleLearnerService? _ruleLearner;
    private readonly SmartMemoryService? _smartMemory;

    public PdfController(
        AppDbContext db,
        IPdfExtractionService extractionService,
        IWebHostEnvironment env,
        IConfiguration configuration,
        ExtractionProgressTracker progressTracker,
        ExcelExportService excelExportService,
        IGeminiService? geminiService = null,
        ExportService? exportService = null,
        CorrectionMemoryService? correctionMemory = null,
        VendorTemplateService? vendorTemplate = null,
        AiRuleLearnerService? ruleLearner = null,
        ToolRoutingRuleService? toolRules = null,
        SmartMemoryService? smartMemory = null)
    {
        _db = db;
        _extractionService = extractionService;
        _env = env;
        _configuration = configuration;
        _progressTracker = progressTracker;
        _excelExportService = excelExportService;
        _exportService = exportService ?? new ExportService();
        _geminiService = geminiService;
        _correctionMemory = correctionMemory;
        _vendorTemplate = vendorTemplate;
        _ruleLearner = ruleLearner;
        _toolRules = toolRules;
        _smartMemory = smartMemory ?? new SmartMemoryService(db, correctionMemory, geminiService);
    }

    private string GetActiveModelName()
    {
        if (_geminiService is { IsConfigured: true })
        {
            return _geminiService.ActiveModel;
        }
        return "Multi-Tool Local (PdfPig + Poppler + Rust + PDFBox + PaddleOCR)";
    }

    private string GetUploadFolder()
    {
        var configured = _configuration["Storage:UploadFolder"] ?? "UploadedPdfs";
        var folder = Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(_env.ContentRootPath, configured);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private string GetImageFolderForStoredFile(string storedFileName)
    {
        var key = storedFileName.Split('_')[0];
        return Path.Combine(GetUploadFolder(), "ExtractedImages", key);
    }

    // Live Per-Page Upload Progress Endpoint
    [HttpGet]
    public IActionResult Progress(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return Json(new { found = false });
        }

        var prog = _progressTracker.GetProgress(jobId);
        if (prog == null)
        {
            return Json(new { found = false });
        }

        return Json(new
        {
            found = true,
            jobId = prog.JobId,
            fileName = prog.FileName,
            currentPage = prog.CurrentPage,
            totalPages = prog.TotalPages,
            currentTool = prog.CurrentTool,
            toolsUsed = prog.ToolsUsed,
            isComplete = prog.IsComplete,
            errorMessage = prog.ErrorMessage,
            redirectUrl = prog.RedirectUrl
        });
    }

    [HttpGet]
    public async Task<IActionResult> Upload(CancellationToken cancellationToken)
    {
        var templates = _vendorTemplate != null
            ? (await _vendorTemplate.GetAllTemplatesAsync(cancellationToken)).Where(t => t.Enabled).ToList()
            : new List<VendorTemplate>();
        var activeToolRules = _toolRules != null
            ? (await _toolRules.GetAllRulesAsync(cancellationToken)).Count(r => r.Enabled)
            : 0;
        return View(new PdfUploadViewModel
        {
            ActiveGeminiModel = GetActiveModelName(),
            ExtractionMode = ExtractionMode.TokenSaver,
            AvailableTemplates = templates,
            EnabledToolRulesCount = activeToolRules
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Upload(PdfUploadViewModel model, [FromForm] string? jobId, CancellationToken cancellationToken)
    {
        if (model.Files == null || model.Files.Count == 0)
        {
            ModelState.AddModelError(nameof(model.Files), "Please select at least one PDF file.");
            model.ActiveGeminiModel = GetActiveModelName();
            model.AvailableTemplates = _vendorTemplate != null
                ? (await _vendorTemplate.GetAllTemplatesAsync(cancellationToken)).Where(t => t.Enabled).ToList()
                : new List<VendorTemplate>();
            model.EnabledToolRulesCount = _toolRules != null
                ? (await _toolRules.GetAllRulesAsync(cancellationToken)).Count(r => r.Enabled)
                : 0;
            return View(model);
        }

        var uploadFolder = GetUploadFolder();
        var createdIds = new List<int>();
        var warnings = new List<string>();

        if (!string.IsNullOrWhiteSpace(jobId))
        {
            _progressTracker.CreateJob(model.Files[0].FileName, 1, jobId);
        }

        foreach (var file in model.Files)
        {
            if (file.Length == 0) continue;

            if (!Path.GetExtension(file.FileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Skipped '{file.FileName}' because it is not a .pdf file.");
                continue;
            }

            var (record, errorMsg) = await ProcessAndSaveUploadedFileAsync(
                file,
                model.ExtractionMode,
                model.SelectedTemplateId,
                jobId,
                cancellationToken);
            if (record == null)
            {
                if (!string.IsNullOrWhiteSpace(errorMsg))
                    warnings.Add($"Failed to process '{file.FileName}': {errorMsg}");
                continue;
            }
            createdIds.Add(record.Id);
        }

        await CleanupStaleTempAndCacheFilesAsync(uploadFolder, cancellationToken);

        if (createdIds.Count == 0)
        {
            var errSummary = warnings.Count > 0 ? string.Join(" ", warnings) : "No valid PDF files were uploaded.";
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                _progressTracker.FailJob(jobId, errSummary);
            }
            ModelState.AddModelError(string.Empty, errSummary);
            model.ActiveGeminiModel = GetActiveModelName();
            model.AvailableTemplates = _vendorTemplate != null
                ? (await _vendorTemplate.GetAllTemplatesAsync(cancellationToken)).Where(t => t.Enabled).ToList()
                : new List<VendorTemplate>();
            return View(model);
        }

        if (!string.IsNullOrWhiteSpace(jobId))
        {
            string? redirectUrl = createdIds.Count == 1 ? Url.Action(nameof(Details), new { id = createdIds[0] }) : Url.Action(nameof(Index));
            _progressTracker.CompleteJob(jobId, redirectUrl);
        }

        if (warnings.Count > 0)
        {
            TempData["Warning"] = string.Join(" ", warnings);
        }

        if (createdIds.Count == 1)
        {
            return RedirectToAction(nameof(Details), new { id = createdIds[0] });
        }

        TempData["Success"] = $"Successfully processed {createdIds.Count} PDF files.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Index(
        string? searchQuery,
        string? filterStatus,
        string? toolFilter = null,
        string? complexityFilter = null,
        CancellationToken cancellationToken = default)
    {
        var allDocs = await _db.PdfDocuments
            .OrderByDescending(d => d.UploadedAtUtc)
            .ToListAsync(cancellationToken);

        var insights = new Dictionary<int, (int ComplexityScore, string ToolsText, double? Confidence)>();
        var discoveredTools = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in allDocs)
        {
            var toolList = DetectDocumentToolTags(d);
            foreach (var t in toolList) discoveredTools.Add(t);
            string toolsJoined = string.Join(" + ", toolList);
            int compScore = InferListComplexityScore(d);
            insights[d.Id] = (compScore, toolsJoined, d.StructuralConfidence);
        }

        var filtered = allDocs.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var q = searchQuery.Trim();
            filtered = filtered.Where(d =>
                d.OriginalFileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.RawExtractedText.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filterStatus) && !filterStatus.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(d =>
                d.Status.Equals(filterStatus, StringComparison.OrdinalIgnoreCase) ||
                d.ExtractionMethod.Equals(filterStatus, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(toolFilter) && !toolFilter.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(d =>
                insights.TryGetValue(d.Id, out var info) &&
                info.ToolsText.Contains(toolFilter.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(complexityFilter) && !complexityFilter.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(d =>
            {
                if (!insights.TryGetValue(d.Id, out var info)) return false;
                return complexityFilter switch
                {
                    "1-3" => info.ComplexityScore <= 3,
                    "4-6" => info.ComplexityScore is >= 4 and <= 6,
                    "7-10" => info.ComplexityScore >= 7,
                    _ => true
                };
            });
        }

        var vm = new PdfListViewModel
        {
            Documents = filtered.ToList(),
            SearchQuery = searchQuery,
            FilterStatus = filterStatus ?? "All",
            ToolFilter = toolFilter ?? "All",
            ComplexityFilter = complexityFilter ?? "All",
            AvailableTools = discoveredTools.ToList(),
            DocumentInsights = insights,
            TotalFiles = allDocs.Count,
            TotalPages = allDocs.Sum(d => d.PageCount),
            AiProcessedCount = allDocs.Count(d =>
                d.ExtractionMethod.Contains("Ai", StringComparison.OrdinalIgnoreCase) ||
                !d.ModelUsed.Equals("Local (PdfPig)", StringComparison.OrdinalIgnoreCase))
        };

        return View(vm);
    }

    private static List<string> DetectDocumentToolTags(PdfDocumentRecord d)
    {
        var tags = new List<string>();
        var combined = $"{d.ModelUsed} {d.ExtractionMethod} {d.GetToolSummary()}";
        var json = d.PageTextsJson ?? string.Empty;

        if (combined.Contains("PdfPig", StringComparison.OrdinalIgnoreCase) || json.Contains("Vector", StringComparison.OrdinalIgnoreCase) || json.Contains("Grid", StringComparison.OrdinalIgnoreCase))
            tags.Add("PdfPig");
        if (combined.Contains("Poppler", StringComparison.OrdinalIgnoreCase) || json.Contains("Poppler", StringComparison.OrdinalIgnoreCase))
            tags.Add("C++ Poppler");
        if (combined.Contains("RapidOCR", StringComparison.OrdinalIgnoreCase) || combined.Contains("Img2Table", StringComparison.OrdinalIgnoreCase) ||
            json.Contains("RapidOCR", StringComparison.OrdinalIgnoreCase) || json.Contains("Img2Table", StringComparison.OrdinalIgnoreCase))
            tags.Add("Python OCR (RapidOCR + Img2Table)");
        else if (combined.Contains("Python", StringComparison.OrdinalIgnoreCase) || json.Contains("Python", StringComparison.OrdinalIgnoreCase))
            tags.Add("Python (PyMuPDF + pdfplumber)");
        if (combined.Contains("Surya", StringComparison.OrdinalIgnoreCase) || json.Contains("Surya", StringComparison.OrdinalIgnoreCase))
            tags.Add("Surya OCR");
        if (combined.Contains("Chandra", StringComparison.OrdinalIgnoreCase) || json.Contains("Chandra", StringComparison.OrdinalIgnoreCase))
            tags.Add("Chandra OCR");
        if (combined.Contains("OnnxTR", StringComparison.OrdinalIgnoreCase) || json.Contains("OnnxTR", StringComparison.OrdinalIgnoreCase))
            tags.Add("OnnxTR (docTR)");
        if (combined.Contains("Tabula", StringComparison.OrdinalIgnoreCase) || json.Contains("Tabula", StringComparison.OrdinalIgnoreCase))
            tags.Add("Java Tabula");
        if (combined.Contains("PDFBox", StringComparison.OrdinalIgnoreCase) || json.Contains("Java PDFBox", StringComparison.OrdinalIgnoreCase))
            tags.Add("Java PDFBox");
        if (combined.Contains("Rust", StringComparison.OrdinalIgnoreCase) || json.Contains("pdf-inspector", StringComparison.OrdinalIgnoreCase) || json.Contains("pdf_oxide", StringComparison.OrdinalIgnoreCase))
            tags.Add("Rust (pdf_oxide + inspector)");
        if (combined.Contains("Paddle", StringComparison.OrdinalIgnoreCase) || json.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase))
            tags.Add("Sdcb.PaddleOCR");
        if (combined.Contains("Template", StringComparison.OrdinalIgnoreCase) || json.Contains("Template (", StringComparison.OrdinalIgnoreCase))
            tags.Add("Vendor Template");
        if (combined.Contains("Gemini", StringComparison.OrdinalIgnoreCase) || d.TotalTokens > 0)
            tags.Add("Gemini AI");
        if (tags.Count == 0)
            tags.Add(d.GetToolSummary());

        return tags;
    }

    private static int InferListComplexityScore(PdfDocumentRecord d)
    {
        var json = d.PageTextsJson ?? string.Empty;
        int score = 1;
        if (d.Status.Contains("Partial", StringComparison.OrdinalIgnoreCase) ||
            json.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase) ||
            json.Contains("CAD", StringComparison.OrdinalIgnoreCase) ||
            json.Contains("Scanned", StringComparison.OrdinalIgnoreCase))
        {
            score += 4;
        }
        if (json.Contains("Multi-Zone", StringComparison.OrdinalIgnoreCase) ||
            json.Contains("2-Panel", StringComparison.OrdinalIgnoreCase) ||
            json.Contains("Column-Grid", StringComparison.OrdinalIgnoreCase))
        {
            score += 2;
        }
        if (json.Contains("~~", StringComparison.Ordinal)) score += 1;
        if (json.Contains("[IMG:", StringComparison.OrdinalIgnoreCase)) score += 1;
        if (d.PageCount >= 10) score += d.PageCount >= 30 ? 2 : 1;
        if (d.StructuralConfidence.HasValue && d.StructuralConfidence.Value < 92.0) score += 1;
        return Math.Clamp(score, 1, 10);
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id, CancellationToken cancellationToken)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            pages = new List<PdfPageContent>();
        }

        var correctionRules = _correctionMemory != null
            ? await _correctionMemory.GetAllRulesAsync(cancellationToken)
            : new List<CorrectionRule>();

        var smartAudit = SmartMemoryService.ParseReport(doc.MemoryAuditJson);
        var pendingSuggestions = SmartMemoryService.ParseSuggestions(doc.PendingSuggestionsJson);

        if (smartAudit == null && pages.Count > 0)
        {
            var layout = SmartMemoryService.AnalyzeLayoutProfile(pages);
            var assess = SmartMemoryService.EvaluateStructuralConfidence(pages);
            smartAudit = new SmartMemoryService.SmartMemoryReport(
                layout.SummaryProfile,
                layout.PrimaryKeyword,
                assess.ConfidenceScore,
                assess.ConfidenceScore,
                correctionRules.Count(r => r.Enabled),
                0,
                assess,
                assess,
                new(),
                new());
            if (pendingSuggestions.Count == 0 && doc.PendingSuggestionsJson == null)
            {
                pendingSuggestions = SmartMemoryService.DiscoverPendingSuggestions(pages, correctionRules, layout.PerPage);
            }
        }

        var vm = new PdfDetailsViewModel
        {
            Document = doc,
            Pages = pages,
            ActiveGeminiModel = doc.ActiveGeminiModel ?? GetActiveModelName(),
            CorrectionRules = correctionRules,
            VendorTemplates = _vendorTemplate != null
                ? await _vendorTemplate.GetAllTemplatesAsync(cancellationToken)
                : new List<VendorTemplate>(),
            ToolRules = _toolRules != null
                ? await _toolRules.GetAllRulesAsync(cancellationToken)
                : new List<ToolRoutingRule>(),
            SmartMemoryAudit = smartAudit,
            PendingSuggestions = pendingSuggestions,
            ComplexityAssessment = SmartMemoryService.AssessDocumentComplexity(pages, doc.ModelUsed, smartAudit)
        };

        return View(vm);
    }

    [HttpGet]
    public async Task<IActionResult> ExportExcel(int id, bool excludeStruck = false, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            pages = new List<PdfPageContent>();
        }

        var imageFolder = GetImageFolderForStoredFile(doc.StoredFileName);
        var bytes = _excelExportService.ExportToExcel(doc, pages, excludeStruckCells: excludeStruck, imageFolder: imageFolder);
        var xlsxName = $"{Path.GetFileNameWithoutExtension(doc.OriginalFileName)}_extracted.xlsx";
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", xlsxName);
    }

    [HttpGet]
    public async Task<IActionResult> ViewImage(int id, string fileName, bool download = false, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        var safeName = Path.GetFileName(fileName);
        var fullPath = Path.Combine(GetImageFolderForStoredFile(doc.StoredFileName), safeName);
        if (!System.IO.File.Exists(fullPath))
        {
            return NotFound("Extracted image was not found.");
        }

        var bytes = await System.IO.File.ReadAllBytesAsync(fullPath, cancellationToken);
        return download
            ? File(bytes, "image/png", safeName)
            : File(bytes, "image/png");
    }

    [HttpGet]
    public async Task<IActionResult> ExportText(int id, CancellationToken cancellationToken)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(doc.RawExtractedText ?? string.Empty)).ToArray();
        var txtName = $"{Path.GetFileNameWithoutExtension(doc.OriginalFileName)}_extracted.txt";
        return File(bytes, "text/plain; charset=utf-8", txtName);
    }

    [HttpGet]
    public async Task<IActionResult> ExportCsv(int id, bool excludeStruck = false, bool includeImages = true, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            pages = new List<PdfPageContent>();
        }

        var bytes = _exportService.ExportToCsv(pages, excludeStruck: excludeStruck, includePageHeaders: false, includeImageReferences: includeImages);
        var csvName = $"{Path.GetFileNameWithoutExtension(doc.OriginalFileName)}_extracted.csv";
        return File(bytes, "text/csv; charset=utf-8", csvName);
    }

    [HttpGet]
    public async Task<IActionResult> ExportMarkdown(int id, bool excludeStruck = false, bool includeImages = true, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            pages = new List<PdfPageContent>();
        }

        var bytes = _exportService.ExportToMarkdown(doc, pages, excludeStruck: excludeStruck, includeImageReferences: includeImages);
        var mdName = $"{Path.GetFileNameWithoutExtension(doc.OriginalFileName)}.md";
        return File(bytes, "text/markdown; charset=utf-8", mdName);
    }

    [HttpGet]
    public async Task<IActionResult> ExportCsvPackage(int id, bool excludeStruck = false, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            pages = new List<PdfPageContent>();
        }

        var imageFolder = GetImageFolderForStoredFile(doc.StoredFileName);
        var zipBytes = _exportService.ExportToCsvZipPackage(doc, pages, excludeStruck, imageFolder);
        var zipName = $"{Path.GetFileNameWithoutExtension(doc.OriginalFileName)}_csv_with_images.zip";
        return File(zipBytes, "application/zip", zipName);
    }

    [HttpGet]
    public async Task<IActionResult> ExportDeliverablePackage(int id, bool excludeStruck = false, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            pages = new List<PdfPageContent>();
        }

        var imageFolder = GetImageFolderForStoredFile(doc.StoredFileName);
        var zipBytes = _exportService.ExportDeliverableZipPackage(doc, pages, excludeStruck, imageFolder);
        var zipName = $"{Path.GetFileNameWithoutExtension(doc.OriginalFileName)}_deliverable.zip";
        return File(zipBytes, "application/zip", zipName);
    }

    [HttpGet]
    public async Task<IActionResult> ViewFile(int id, bool download = false, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null)
        {
            return NotFound();
        }

        var fullPath = Path.Combine(GetUploadFolder(), doc.StoredFileName);
        if (!System.IO.File.Exists(fullPath))
        {
            return NotFound("Stored PDF file was not found on disk.");
        }

        var bytes = await System.IO.File.ReadAllBytesAsync(fullPath, cancellationToken);
        return download
            ? File(bytes, "application/pdf", doc.OriginalFileName)
            : File(bytes, "application/pdf");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id, CancellationToken cancellationToken)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc != null)
        {
            var fullPath = Path.Combine(GetUploadFolder(), doc.StoredFileName);
            if (System.IO.File.Exists(fullPath))
            {
                System.IO.File.Delete(fullPath);
            }

            var imageFolder = GetImageFolderForStoredFile(doc.StoredFileName);
            if (Directory.Exists(imageFolder))
            {
                Directory.Delete(imageFolder, recursive: true);
            }

            _db.PdfDocuments.Remove(doc);
            await _db.SaveChangesAsync(cancellationToken);
            TempData["Success"] = $"Deleted '{doc.OriginalFileName}'.";
        }

        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteAll(CancellationToken cancellationToken)
    {
        var allDocs = await _db.PdfDocuments.ToListAsync(cancellationToken);
        if (allDocs.Count > 0)
        {
            _db.PdfDocuments.RemoveRange(allDocs);
            await _db.SaveChangesAsync(cancellationToken);
        }

        var uploadFolder = GetUploadFolder();
        if (Directory.Exists(uploadFolder))
        {
            foreach (var file in Directory.GetFiles(uploadFolder))
            {
                System.IO.File.Delete(file);
            }
            var imagesDir = Path.Combine(uploadFolder, "ExtractedImages");
            if (Directory.Exists(imagesDir))
            {
                Directory.Delete(imagesDir, recursive: true);
            }
        }

        TempData["Success"] = "Cleared all uploaded PDFs and extracted data.";
        return RedirectToAction(nameof(Index));
    }

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        return Content("An unexpected error occurred while processing your request.");
    }

    private static void TryDeleteFileAndImages(string pdfPath, string imageFolder)
    {
        try
        {
            if (System.IO.File.Exists(pdfPath))
            {
                System.IO.File.Delete(pdfPath);
            }
            if (Directory.Exists(imageFolder))
            {
                Directory.Delete(imageFolder, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup errors
        }
    }

    private async Task CleanupStaleTempAndCacheFilesAsync(string uploadFolder, CancellationToken cancellationToken)
    {
        try
        {
            if (!Directory.Exists(uploadFolder)) return;

            var cacheFile = Path.Combine(uploadFolder, "layout_patterns.json");
            if (System.IO.File.Exists(cacheFile))
            {
                System.IO.File.Delete(cacheFile);
            }

            var knownStoredFiles = await _db.PdfDocuments
                .Select(d => d.StoredFileName)
                .ToListAsync(cancellationToken);
            var knownSet = new HashSet<string>(knownStoredFiles, StringComparer.OrdinalIgnoreCase);
            var knownKeys = new HashSet<string>(
                knownStoredFiles.Select(f => f.Split('_')[0]),
                StringComparer.OrdinalIgnoreCase);

            foreach (var file in Directory.GetFiles(uploadFolder))
            {
                var name = Path.GetFileName(file);
                if (name.Equals(".gitkeep", StringComparison.OrdinalIgnoreCase)) continue;
                if (!knownSet.Contains(name))
                {
                    var age = DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(file);
                    if (age.TotalMinutes >= 10 || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        System.IO.File.Delete(file);
                    }
                }
            }

            var imagesRoot = Path.Combine(uploadFolder, "ExtractedImages");
            if (Directory.Exists(imagesRoot))
            {
                foreach (var dir in Directory.GetDirectories(imagesRoot))
                {
                    var key = Path.GetFileName(dir);
                    if (!knownKeys.Contains(key))
                    {
                        var age = DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir);
                        if (age.TotalMinutes >= 10)
                        {
                            Directory.Delete(dir, recursive: true);
                        }
                    }
                }
            }
        }
        catch
        {
            // Best-effort stale file cleanup
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveCorrectionRule(
        int docId,
        CorrectionRuleType ruleType,
        string? columnFilter,
        string findText,
        string? replaceWith,
        string? pageFilter,
        string? matchKeyword,
        string? notes,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(findText))
        {
            TempData["Warning"] = "Rule text cannot be empty.";
            return RedirectToAction(nameof(Details), new { id = docId });
        }

        if (_correctionMemory != null)
        {
            await _correctionMemory.AddRuleAsync(
                ruleType,
                columnFilter,
                findText,
                replaceWith,
                pageFilter,
                matchKeyword,
                notes,
                cancellationToken);
        }
        else
        {
            _db.CorrectionRules.Add(new CorrectionRule
            {
                RuleType = ruleType,
                ColumnFilter = string.IsNullOrWhiteSpace(columnFilter) ? null : columnFilter.Trim(),
                FindText = findText.Trim(),
                ReplaceWith = replaceWith,
                PageFilter = string.IsNullOrWhiteSpace(pageFilter) ? null : pageFilter.Trim(),
                MatchKeyword = string.IsNullOrWhiteSpace(matchKeyword) ? null : matchKeyword.Trim(),
                Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(),
                Enabled = true,
                CreatedAtUtc = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(cancellationToken);
        }

        int hits = await ApplyCorrectionsAndSaveDocumentAsync(docId, cancellationToken);
        TempData["Success"] = $"Saved Correction Memory rule and applied {hits} fix(es) to this document.";
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EditCorrectionRule(
        int id,
        int docId,
        CorrectionRuleType ruleType,
        string? columnFilter,
        string findText,
        string? replaceWith,
        string? pageFilter,
        string? matchKeyword,
        string? notes,
        bool enabled = true,
        bool applyNow = true,
        CancellationToken cancellationToken = default)
    {
        if (_correctionMemory == null || string.IsNullOrWhiteSpace(findText))
        {
            TempData["Warning"] = "Rule text cannot be empty.";
            return RedirectToAction(nameof(Details), new { id = docId });
        }

        var updated = await _correctionMemory.UpdateRuleAsync(
            id, ruleType, columnFilter, findText, replaceWith, pageFilter, matchKeyword, notes, enabled, cancellationToken);

        int hits = 0;
        if (updated != null && applyNow && updated.Enabled)
        {
            hits = await ApplyCorrectionsAndSaveDocumentAsync(docId, cancellationToken);
        }

        TempData["Success"] = updated != null
            ? $"Updated Correction Memory rule (#{id}) and applied {hits} fix(es)."
            : "Rule not found.";
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> PreviewCorrectionRule(
        int docId,
        CorrectionRuleType ruleType,
        string? columnFilter,
        string findText,
        string? replaceWith,
        string? pageFilter,
        string? matchKeyword,
        CancellationToken cancellationToken)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == docId, cancellationToken);
        if (doc == null) return NotFound();

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            return Json(new { matchCount = 0, pageCount = 0, samples = Array.Empty<object>() });
        }

        var candidate = new CorrectionRule
        {
            RuleType = ruleType,
            ColumnFilter = string.IsNullOrWhiteSpace(columnFilter) ? null : columnFilter.Trim(),
            FindText = (findText ?? string.Empty).Trim(),
            ReplaceWith = replaceWith,
            PageFilter = string.IsNullOrWhiteSpace(pageFilter) ? null : pageFilter.Trim(),
            MatchKeyword = string.IsNullOrWhiteSpace(matchKeyword) ? null : matchKeyword.Trim(),
            Enabled = true
        };

        var preview = CorrectionMemoryService.PreviewRuleMatches(pages, candidate);
        return Json(new
        {
            matchCount = preview.MatchCount,
            pageCount = preview.PageCount,
            samples = preview.Samples.Select(s => new
            {
                pageNumber = s.PageNumber,
                rowIndex = s.RowIndex,
                columnName = s.ColumnName,
                before = s.Before,
                after = s.After
            })
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SuggestCorrectionRules(int docId, CancellationToken cancellationToken)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == docId, cancellationToken);
        if (doc == null) return NotFound();

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            return Json(new { suggestions = Array.Empty<object>() });
        }

        var existingRules = _correctionMemory != null
            ? await _correctionMemory.GetAllRulesAsync(cancellationToken)
            : new List<CorrectionRule>();

        var suggestions = CorrectionMemoryService.SuggestRulesFromDocument(pages, existingRules);
        return Json(new
        {
            suggestions = suggestions.Select(s => new
            {
                ruleType = (int)s.RuleType,
                ruleTypeName = s.RuleType.ToString(),
                columnFilter = s.ColumnFilter ?? string.Empty,
                findText = s.FindText,
                replaceWith = s.ReplaceWith ?? string.Empty,
                matchCount = s.MatchCount,
                pagesSummary = s.PagesSummary,
                reason = s.Reason
            })
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> InlineEditCell(
        int docId,
        int pageNumber,
        int rowIndex,
        int colIndex,
        string newValue,
        bool saveAsRule = false,
        string? columnFilter = null,
        string? pageFilter = null,
        CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == docId, cancellationToken);
        if (doc == null) return NotFound();

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            return BadRequest("Could not parse document pages.");
        }

        var (updated, oldVal, normalizedNew, detectedHeader) =
            CorrectionMemoryService.EditSingleCell(pages, pageNumber, rowIndex, colIndex, newValue);

        int docHits = updated ? 1 : 0;
        bool savedRule = false;

        if (saveAsRule && !string.IsNullOrWhiteSpace(oldVal) && !string.Equals(oldVal, normalizedNew, StringComparison.Ordinal))
        {
            string oldPlain = oldVal.Replace("~~", "").Trim();
            string newPlain = normalizedNew.Replace("~~", "").Trim();
            CorrectionRuleType inferredType;
            string findTxt;
            string? repTxt;

            if (rowIndex == 0 && string.Equals(oldPlain, newPlain, StringComparison.Ordinal) == false)
            {
                inferredType = CorrectionRuleType.RenameHeader;
                findTxt = oldPlain;
                repTxt = normalizedNew;
            }
            else if (oldVal.Contains("~~") && !normalizedNew.Contains("~~") && string.Equals(oldPlain, newPlain, StringComparison.OrdinalIgnoreCase))
            {
                inferredType = CorrectionRuleType.ForcePlain;
                findTxt = oldPlain;
                repTxt = null;
            }
            else if (!oldVal.Contains("~~") && normalizedNew.Contains("~~") && string.Equals(oldPlain, newPlain, StringComparison.OrdinalIgnoreCase))
            {
                inferredType = CorrectionRuleType.ForceStrike;
                findTxt = oldPlain;
                repTxt = null;
            }
            else
            {
                inferredType = CorrectionRuleType.ReplaceText;
                findTxt = oldPlain;
                repTxt = normalizedNew;
            }

            if (_correctionMemory != null && !string.IsNullOrWhiteSpace(findTxt))
            {
                string? colScope = rowIndex == 0
                    ? null
                    : (!string.IsNullOrWhiteSpace(columnFilter) ? columnFilter.Trim() : detectedHeader);
                await _correctionMemory.AddRuleAsync(
                    inferredType,
                    colScope,
                    findTxt,
                    repTxt,
                    string.IsNullOrWhiteSpace(pageFilter) ? null : pageFilter.Trim(),
                    matchKeyword: null,
                    notes: $"Learned from inline cell edit (Page {pageNumber})",
                    cancellationToken);
                savedRule = true;
                docHits += await _correctionMemory.ApplyEnabledRulesAsync(pages, cancellationToken);
            }
        }

        if (updated || docHits > 0)
        {
            doc.PageTextsJson = JsonSerializer.Serialize(pages);
            doc.RawExtractedText = BuildRawTextFromPages(pages, doc.RawExtractedText);
            await _db.SaveChangesAsync(cancellationToken);
        }

        return Json(new
        {
            ok = true,
            updated = updated || docHits > 0,
            savedRule,
            docHits,
            updatedValue = normalizedNew,
            message = savedRule
                ? $"Updated cell & saved Memory Rule ({docHits} total cell(s) fixed)."
                : (updated ? "Updated this cell and saved document." : "No changes detected.")
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleCorrectionRule(int id, int docId, CancellationToken cancellationToken)
    {
        var rule = await _db.CorrectionRules.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rule != null)
        {
            rule.Enabled = !rule.Enabled;
            await _db.SaveChangesAsync(cancellationToken);
        }
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteCorrectionRule(int id, int docId, CancellationToken cancellationToken)
    {
        var rule = await _db.CorrectionRules.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rule != null)
        {
            _db.CorrectionRules.Remove(rule);
            await _db.SaveChangesAsync(cancellationToken);
        }
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReapplyCorrections(int id, CancellationToken cancellationToken)
    {
        int hits = await ApplyCorrectionsAndSaveDocumentAsync(id, cancellationToken);
        TempData["Success"] = hits > 0
            ? $"Smart Correction Memory updated {hits} cell(s) (with blast-radius safety & sheet scoping)."
            : "All enabled Correction Memory rules checked — no further changes needed (see Smart Memory Audit for details).";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ApprovePendingSuggestions(int docId, [FromForm] string[]? selectedKeys, CancellationToken cancellationToken)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == docId, cancellationToken);
        if (doc == null) return NotFound();

        List<PdfPageContent> pages;
        try { pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new(); }
        catch { pages = new(); }

        var pending = SmartMemoryService.ParseSuggestions(doc.PendingSuggestionsJson);
        if (pending.Count == 0 && pages.Count > 0)
        {
            var existing = await _db.CorrectionRules.ToListAsync(cancellationToken);
            pending = SmartMemoryService.DiscoverPendingSuggestions(pages, existing);
        }

        var keySet = selectedKeys is { Length: > 0 }
            ? selectedKeys.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var chosen = keySet == null ? pending : pending.Where(p => keySet.Contains(p.Key)).ToList();

        int saved = _smartMemory != null
            ? await _smartMemory.ApproveSuggestionsAsync(chosen, cancellationToken)
            : 0;
        int hits = await ApplyCorrectionsAndSaveDocumentAsync(docId, cancellationToken);

        TempData["Success"] = $"Approved {saved} sheet-scoped Correction Memory rule(s) and fixed {hits} cell(s).";
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DismissPendingSuggestions(int docId, CancellationToken cancellationToken)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == docId, cancellationToken);
        if (doc == null) return NotFound();
        doc.PendingSuggestionsJson = "[]";
        await _db.SaveChangesAsync(cancellationToken);
        TempData["Success"] = "Dismissed pending rule suggestions for this document.";
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UndoAppliedRuleOnDoc(int docId, int ruleId, bool disableGlobally = false, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == docId, cancellationToken);
        if (doc == null) return NotFound();

        if (_smartMemory == null) return RedirectToAction(nameof(Details), new { id = docId });
        var (ok, message, _) = await _smartMemory.UndoAppliedRuleOnDocumentAsync(doc, ruleId, disableGlobally, cancellationToken);
        TempData[ok ? "Success" : "Warning"] = message;
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RestrictRuleScope(int docId, int ruleId, string? matchKeyword, string? pageFilter = null, CancellationToken cancellationToken = default)
    {
        if (_smartMemory == null) return RedirectToAction(nameof(Details), new { id = docId });
        var (ok, message) = await _smartMemory.RestrictRuleScopeAsync(ruleId, matchKeyword, pageFilter, cancellationToken);
        TempData[ok ? "Success" : "Warning"] = message;
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpGet]
    public async Task<IActionResult> PagePreview(int id, int page = 1, CancellationToken cancellationToken = default)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null) return NotFound();

        var pdfPath = Path.Combine(GetUploadFolder(), doc.StoredFileName);
        if (!System.IO.File.Exists(pdfPath)) return NotFound("Original PDF file not found.");

        int zeroBased = Math.Clamp(page - 1, 0, Math.Max(0, doc.PageCount - 1));
        try
        {
            using var pdfStream = System.IO.File.OpenRead(pdfPath);
#pragma warning disable CA1416
            using var bmp = Conversion.ToImage(pdfStream, page: new Index(zeroBased), options: new RenderOptions(Dpi: 150));
#pragma warning restore CA1416
            using var data = bmp.Encode(SKEncodedImageFormat.Png, 90);
            return File(data.ToArray(), "image/png");
        }
        catch (Exception ex)
        {
            return BadRequest($"Could not render preview: {ex.Message}");
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveVendorTemplate(
        int docId,
        string name,
        string? matchKeyword,
        int? pageFilter,
        string zonesJson,
        CancellationToken cancellationToken)
    {
        if (_vendorTemplate == null || string.IsNullOrWhiteSpace(name))
        {
            TempData["Warning"] = "Template name is required.";
            return RedirectToAction(nameof(Details), new { id = docId });
        }

        var saved = await _vendorTemplate.SaveTemplateAsync(name, matchKeyword, pageFilter, zonesJson, cancellationToken);
        bool applied = await ReExtractDocumentWithTemplateAsync(docId, saved.Id, cancellationToken);
        TempData["Success"] = applied
            ? $"Saved non-AI Vendor Template '{saved.Name}' and re-extracted this PDF using it."
            : $"Saved non-AI Vendor Template '{saved.Name}'.";
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ApplyVendorTemplate(int id, int docId, CancellationToken cancellationToken)
    {
        bool applied = await ReExtractDocumentWithTemplateAsync(docId, id, cancellationToken);
        TempData["Success"] = applied
            ? "Applied Vendor Template offline via PdfPig without AI."
            : "Template could not extract rows from this PDF (check zone boundaries).";
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleVendorTemplate(int id, int docId, CancellationToken cancellationToken)
    {
        if (_vendorTemplate != null)
        {
            await _vendorTemplate.ToggleTemplateAsync(id, cancellationToken);
        }
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteVendorTemplate(int id, int docId, CancellationToken cancellationToken)
    {
        if (_vendorTemplate != null)
        {
            await _vendorTemplate.DeleteTemplateAsync(id, cancellationToken);
        }
        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveToolRule(
        int docId,
        string name,
        string? pageFilter,
        string? matchKeyword,
        ToolRuleCondition condition,
        ToolRuleStrategy strategy,
        bool maskExtractedImagesFromOcr = true,
        bool preserveStrikethrough = true,
        int priority = 100,
        bool applyNow = false,
        CancellationToken cancellationToken = default)
    {
        if (_toolRules == null || string.IsNullOrWhiteSpace(name))
        {
            TempData["Warning"] = "Please enter a rule name.";
            return RedirectToAction(nameof(Details), new { id = docId });
        }

        var rule = await _toolRules.AddRuleAsync(
            name,
            pageFilter,
            matchKeyword,
            condition,
            strategy,
            maskExtractedImagesFromOcr,
            preserveStrikethrough,
            priority,
            cancellationToken);

        if (applyNow && docId > 0)
        {
            await ReExtractDocumentInternalAsync(docId, null, ExtractionMode.MultiToolConsensus, clearImagesFirst: true, cancellationToken);
            TempData["Success"] = $"Saved tool rule '{rule.Name}' and re-extracted document via Multi-Tool Consensus.";
        }
        else
        {
            TempData["Success"] = $"Saved tool rule '{rule.Name}'. Click Re-Extract to apply to this PDF.";
        }

        return RedirectToAction(nameof(Details), new { id = docId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleToolRule(int id, int docId, CancellationToken cancellationToken)
    {
        if (_toolRules != null) await _toolRules.ToggleRuleAsync(id, cancellationToken);
        return docId > 0 ? RedirectToAction(nameof(Details), new { id = docId }) : RedirectToAction(nameof(Upload));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteToolRule(int id, int docId, CancellationToken cancellationToken)
    {
        if (_toolRules != null) await _toolRules.DeleteRuleAsync(id, cancellationToken);
        TempData["Success"] = "Deleted tool routing rule.";
        return docId > 0 ? RedirectToAction(nameof(Details), new { id = docId }) : RedirectToAction(nameof(Upload));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReExtract(int id, [FromForm] string? jobId, [FromForm] ExtractionMode? mode, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(jobId))
        {
            _progressTracker.CreateJob($"Document #{id}", 1, jobId);
            _progressTracker.UpdateTool(jobId, "Starting Re-Extract...");
        }

        var runMode = mode ?? ExtractionMode.TokenSaver;
        var (ok, imgCount, below95Count, pageCount, err) = await ReExtractDocumentInternalAsync(
            id,
            vendorTemplateId: null,
            mode: runMode,
            clearImagesFirst: true,
            cancellationToken,
            jobId);

        if (!ok)
        {
            if (!string.IsNullOrWhiteSpace(jobId)) _progressTracker.FailJob(jobId, err ?? "Re-Extract failed.");
            TempData["Warning"] = err ?? "Could not re-extract this PDF (source file missing or read error).";
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(jobId)) _progressTracker.CompleteJob(jobId);
            TempData["Success"] = $"Re-extracted {pageCount} page(s) ({runMode}): {imgCount} image(s)/figure(s) captured, {below95Count} verifiable page(s) below 95% accuracy.";
        }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> LearnRulesWithAi(int id, [FromForm] string? jobId, CancellationToken cancellationToken)
    {
        if (_ruleLearner == null)
        {
            TempData["Warning"] = "AI rule learner service is not configured.";
            return RedirectToAction(nameof(Details), new { id });
        }

        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (doc == null) return NotFound();

        if (!string.IsNullOrWhiteSpace(jobId))
        {
            _progressTracker.CreateJob(doc.OriginalFileName, Math.Max(1, doc.PageCount), jobId);
            _progressTracker.UpdateTool(jobId, "AI Rule Learner (inspecting <95% sample pages)");
        }

        var pdfPath = Path.Combine(GetUploadFolder(), doc.StoredFileName);
        if (!System.IO.File.Exists(pdfPath))
        {
            if (!string.IsNullOrWhiteSpace(jobId)) _progressTracker.FailJob(jobId, "Source PDF not found.");
            TempData["Warning"] = "Original uploaded PDF was not found on disk.";
            return RedirectToAction(nameof(Details), new { id });
        }

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            pages = new List<PdfPageContent>();
        }

        var imageFolder = GetImageFolderForStoredFile(doc.StoredFileName);
        Directory.CreateDirectory(imageFolder);

        var outcome = await _ruleLearner.LearnRulesAndReExtractAsync(doc, pages, pdfPath, imageFolder, cancellationToken, jobId);
        if (outcome.Usage != null)
        {
            doc.InputTokens += outcome.Usage.InputTokens;
            doc.OutputTokens += outcome.Usage.OutputTokens;
            doc.ThinkingTokens += outcome.Usage.ThinkingTokens;
            doc.TotalTokens += outcome.Usage.TotalTokens;
        }

        if (outcome.UpdatedPages != null && outcome.UpdatedPages.Count > 0)
        {
            doc.PageCount = outcome.UpdatedPages.Count;
            doc.PageTextsJson = JsonSerializer.Serialize(outcome.UpdatedPages);
            doc.RawExtractedText = BuildRawTextFromPages(outcome.UpdatedPages, doc.RawExtractedText);
            if (!string.IsNullOrWhiteSpace(outcome.ProviderUsed))
            {
                doc.ExtractionMethod = "HybridAi";
                doc.ModelUsed = outcome.ProviderUsed;
                doc.ActiveGeminiModel = outcome.ProviderUsed;
            }
            doc.Notes = outcome.Message;
            await _db.SaveChangesAsync(cancellationToken);
        }
        else if (outcome.Usage != null)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(jobId))
        {
            _progressTracker.CompleteJob(jobId);
        }

        TempData[outcome.Success ? "Success" : "Warning"] = outcome.Message;
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task<bool> ReExtractDocumentWithTemplateAsync(int docId, int templateId, CancellationToken cancellationToken)
    {
        var (ok, _, _, _, _) = await ReExtractDocumentInternalAsync(
            docId,
            templateId,
            ExtractionMode.NativeOnly,
            clearImagesFirst: false,
            cancellationToken);
        return ok;
    }

    private async Task<(bool Ok, int ImageCount, int Below95Count, int PageCount, string? Error)> ReExtractDocumentInternalAsync(
        int docId,
        int? vendorTemplateId,
        ExtractionMode mode,
        bool clearImagesFirst,
        CancellationToken cancellationToken,
        string? jobId = null)
    {
        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == docId, cancellationToken);
        if (doc == null) return (false, 0, 0, 0, "Document not found.");

        var pdfPath = Path.Combine(GetUploadFolder(), doc.StoredFileName);
        if (!System.IO.File.Exists(pdfPath)) return (false, 0, 0, 0, "Source PDF file is no longer on disk.");

        var imageFolder = GetImageFolderForStoredFile(doc.StoredFileName);
        if (clearImagesFirst && Directory.Exists(imageFolder))
        {
            try
            {
                Directory.Delete(imageFolder, recursive: true);
            }
            catch
            {
                // Best-effort stale image cleanup
            }
        }
        Directory.CreateDirectory(imageFolder);

        var extraction = await _extractionService.ExtractAsync(
            pdfPath,
            mode,
            imageFolder,
            jobId: jobId,
            progress: null,
            cancellationToken,
            vendorTemplateId: vendorTemplateId);

        if (extraction.Status == "Error")
        {
            return (false, 0, 0, 0, extraction.Notes);
        }

        var (finalPages, upgradedByAi) = await RunSelfLearnAndHealPostPassAsync(doc, extraction.Pages, pdfPath, imageFolder, mode, jobId, cancellationToken);

        ApplyExtractionResultToRecord(doc, extraction, finalPages, upgradedByAi);
        await _db.SaveChangesAsync(cancellationToken);

        int imgCount = finalPages.Sum(p => p.Images?.Count(i => i.IsMeaningfulPhoto) ?? 0);
        int below95Count = finalPages.Count(p => p.GroundTruthAvailable && p.WordAccuracy is < AiRuleLearnerService.TargetAccuracyThreshold);
        return (true, imgCount, below95Count, finalPages.Count, null);
    }

    private async Task<(List<PdfPageContent> Pages, bool UpgradedByAi)> RunSelfLearnAndHealPostPassAsync(
        PdfDocumentRecord doc,
        List<PdfPageContent> pages,
        string pdfPath,
        string imageFolder,
        ExtractionMode mode,
        string? jobId,
        CancellationToken cancellationToken)
    {
        bool upgradedByAi = false;
        if (_smartMemory != null)
        {
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                _progressTracker.UpdateTool(jobId, "Verifying formatting & applying learned rules...");
            }
            var (report, pending) = await _smartMemory.ApplySmartRulesWithAuditAsync(pages, cancellationToken);
            var (promotedCount, remaining) = await _smartMemory.AutoVerifyAndPromoteSafeSuggestionsAsync(pages, pending, cancellationToken);
            if (promotedCount > 0)
            {
                (report, remaining) = await _smartMemory.ApplySmartRulesWithAuditAsync(pages, cancellationToken);
                remaining = (await _smartMemory.AutoVerifyAndPromoteSafeSuggestionsAsync(pages, remaining, cancellationToken)).RemainingSuggestions;
            }
            doc.LayoutProfile = report.LayoutProfile;
            doc.StructuralConfidence = report.AfterConfidence;
            doc.MemoryAuditJson = JsonSerializer.Serialize(report);
            doc.PendingSuggestionsJson = JsonSerializer.Serialize(remaining);
        }
        else if (_correctionMemory != null)
        {
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                _progressTracker.UpdateTool(jobId, "Applying saved rules...");
            }
            await _correctionMemory.ApplyEnabledRulesAsync(pages, cancellationToken);
        }

        // Autonomous Self-Heal: when in Auto Smart Mode (TokenSaver) and any page still drops <90% words,
        // automatically learn bounded scoped rules & recover missing content within a fast bounded time budget.
        int below90Count = pages.Count(p => p.GroundTruthAvailable && p.WordAccuracy is < 90.0);
        if (mode == ExtractionMode.TokenSaver &&
            below90Count > 0 &&
            _ruleLearner != null &&
            _geminiService is { IsConfigured: true })
        {
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                _progressTracker.UpdateTool(jobId, $"Auto-healing {below90Count} complex page(s) & learning reusable rules...");
            }
            doc.PageTextsJson = JsonSerializer.Serialize(pages);
            doc.RawExtractedText = BuildRawTextFromPages(pages, doc.RawExtractedText);
            using var healCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            healCts.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                var outcome = await _ruleLearner.LearnRulesAndReExtractAsync(doc, pages, pdfPath, imageFolder, healCts.Token, jobId);
                if (outcome.Usage != null)
                {
                    doc.InputTokens += outcome.Usage.InputTokens;
                    doc.OutputTokens += outcome.Usage.OutputTokens;
                    doc.ThinkingTokens += outcome.Usage.ThinkingTokens;
                    doc.TotalTokens += outcome.Usage.TotalTokens;
                }
                if (outcome.UpdatedPages is { Count: > 0 } &&
                    (outcome.AfterBelow95Count < pages.Count(p => p.GroundTruthAvailable && p.WordAccuracy is < AiRuleLearnerService.TargetAccuracyThreshold) ||
                     outcome.AfterAvgAccuracy > outcome.BeforeAvgAccuracy))
                {
                    pages = outcome.UpdatedPages;
                    upgradedByAi = true;
                    if (!string.IsNullOrWhiteSpace(outcome.ProviderUsed))
                    {
                        doc.ExtractionMethod = "HybridAi";
                        doc.ModelUsed = outcome.ProviderUsed;
                        doc.ActiveGeminiModel = outcome.ProviderUsed;
                    }
                    if (_smartMemory != null)
                    {
                        var (healedReport, healedPending) = await _smartMemory.ApplySmartRulesWithAuditAsync(pages, cancellationToken);
                        var (_, remainingAfterHeal) = await _smartMemory.AutoVerifyAndPromoteSafeSuggestionsAsync(pages, healedPending, cancellationToken);
                        doc.LayoutProfile = healedReport.LayoutProfile;
                        doc.StructuralConfidence = healedReport.AfterConfidence;
                        doc.MemoryAuditJson = JsonSerializer.Serialize(healedReport);
                        doc.PendingSuggestionsJson = JsonSerializer.Serialize(remainingAfterHeal);
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Preserve complete local/Python output if external AI rescue exceeds the fast upload budget
            }
        }

        return (pages, upgradedByAi);
    }

    private static void ApplyExtractionResultToRecord(PdfDocumentRecord doc, PdfExtractionResult extraction, List<PdfPageContent>? finalPages = null, bool upgradedByAi = false)
    {
        var pagesToSave = finalPages ?? extraction.Pages;
        doc.PageCount = pagesToSave.Count;
        if (!upgradedByAi)
        {
            doc.ExtractionMethod = extraction.ExtractionMethod;
            doc.ModelUsed = extraction.ModelUsed;
        }
        doc.Status = extraction.Status;
        doc.RawExtractedText = BuildRawTextFromPages(pagesToSave, extraction.RawText);
        doc.PageTextsJson = JsonSerializer.Serialize(pagesToSave);
        doc.Notes = extraction.Notes;
    }

    private async Task<int> ApplyCorrectionsAndSaveDocumentAsync(int docId, CancellationToken cancellationToken)
    {
        if (_correctionMemory == null && _smartMemory == null) return 0;

        var doc = await _db.PdfDocuments.FirstOrDefaultAsync(d => d.Id == docId, cancellationToken);
        if (doc == null) return 0;

        List<PdfPageContent> pages;
        try
        {
            pages = JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson) ?? new List<PdfPageContent>();
        }
        catch
        {
            return 0;
        }

        if (_smartMemory != null)
        {
            var (report, pending) = await _smartMemory.ApplySmartRulesWithAuditAsync(pages, cancellationToken);
            doc.LayoutProfile = report.LayoutProfile;
            doc.StructuralConfidence = report.AfterConfidence;
            doc.MemoryAuditJson = JsonSerializer.Serialize(report);
            doc.PendingSuggestionsJson = JsonSerializer.Serialize(pending);
            if (report.TotalHitsApplied > 0)
            {
                doc.PageTextsJson = JsonSerializer.Serialize(pages);
                doc.RawExtractedText = BuildRawTextFromPages(pages, doc.RawExtractedText);
            }
            await _db.SaveChangesAsync(cancellationToken);
            return report.TotalHitsApplied;
        }

        int hits = await _correctionMemory!.ApplyEnabledRulesAsync(pages, cancellationToken);
        if (hits > 0)
        {
            doc.PageTextsJson = JsonSerializer.Serialize(pages);
            doc.RawExtractedText = BuildRawTextFromPages(pages, doc.RawExtractedText);
            await _db.SaveChangesAsync(cancellationToken);
        }
        return hits;
    }

    private async Task<(PdfDocumentRecord? Record, string? Error)> ProcessAndSaveUploadedFileAsync(
        IFormFile file,
        ExtractionMode mode,
        int? selectedTemplateId,
        string? jobId,
        CancellationToken cancellationToken)
    {
        var uploadFolder = GetUploadFolder();
        var storedFileName = $"{Guid.NewGuid():N}_{Path.GetFileName(file.FileName)}";
        var fullPath = Path.Combine(uploadFolder, storedFileName);

        await using (var stream = new FileStream(fullPath, FileMode.Create))
        {
            await file.CopyToAsync(stream, cancellationToken);
        }

        var imageFolder = GetImageFolderForStoredFile(storedFileName);
        PdfExtractionResult extraction;
        try
        {
            extraction = await _extractionService.ExtractAsync(
                fullPath,
                mode,
                imageFolder,
                jobId,
                null,
                cancellationToken,
                selectedTemplateId);
        }
        catch
        {
            TryDeleteFileAndImages(fullPath, imageFolder);
            throw;
        }

        if (extraction.Status == "Error")
        {
            TryDeleteFileAndImages(fullPath, imageFolder);
            return (null, extraction.Notes);
        }

        var record = new PdfDocumentRecord
        {
            OriginalFileName = Path.GetFileName(file.FileName),
            StoredFileName = storedFileName,
            FileSizeBytes = file.Length,
            PageCount = extraction.PageCount,
            ExtractionMethod = extraction.ExtractionMethod,
            Status = extraction.Status,
            UploadedAtUtc = DateTime.UtcNow,
            RawExtractedText = BuildRawTextFromPages(extraction.Pages, extraction.RawText),
            PageTextsJson = JsonSerializer.Serialize(extraction.Pages),
            Notes = extraction.Notes,
            Mode = extraction.Mode,
            ActiveGeminiModel = extraction.ActiveGeminiModel ?? GetActiveModelName(),
            ModelUsed = string.IsNullOrWhiteSpace(extraction.ModelUsed) ? "Local (PdfPig)" : extraction.ModelUsed,
            InputTokens = extraction.InputTokens,
            OutputTokens = extraction.OutputTokens,
            ThinkingTokens = extraction.ThinkingTokens,
            TotalTokens = extraction.TotalTokens
        };

        var (finalPages, _) = await RunSelfLearnAndHealPostPassAsync(record, extraction.Pages, fullPath, imageFolder, mode, jobId, cancellationToken);
        record.PageCount = finalPages.Count;
        record.PageTextsJson = JsonSerializer.Serialize(finalPages);
        record.RawExtractedText = BuildRawTextFromPages(finalPages, extraction.RawText);

        if (!string.IsNullOrWhiteSpace(jobId))
        {
            _progressTracker.UpdateTool(jobId, "Finalizing clean deliverable package...");
        }

        _db.PdfDocuments.Add(record);
        await _db.SaveChangesAsync(cancellationToken);
        return (record, null);
    }

    private static string BuildRawTextFromPages(IList<PdfPageContent> pages, string fallbackText)
    {
        if (pages == null || pages.Count == 0) return fallbackText;
        var sb = new StringBuilder();
        foreach (var p in pages)
        {
            sb.AppendLine($"=== PAGE {p.PageNumber} ({p.ExtractionType}) ===");
            sb.AppendLine(p.Content);
            sb.AppendLine();
        }
        return sb.ToString().Trim();
    }
}
