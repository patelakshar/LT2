using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PdfSolverMvc.Data;
using PdfSolverMvc.Models;
using PdfSolverMvc.Models.ViewModels;
using PdfSolverMvc.Services;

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
    private readonly LocalLlmVlmService? _localLlmVlmService;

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
        LocalLlmVlmService? localLlmVlmService = null)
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
        _localLlmVlmService = localLlmVlmService;
    }

    private string GetActiveModelName()
    {
        if (_geminiService is { IsConfigured: true })
        {
            return _geminiService.ActiveModel;
        }
        var ollamaModel = _localLlmVlmService?.ActiveVisionModel ?? (_configuration["Ollama:VisionModel"] ?? "qwen2.5vl:3b");
        return (_localLlmVlmService?.IsEnabled ?? false)
            ? $"Python + Ollama ({ollamaModel})"
            : "Local Deterministic";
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
            isComplete = prog.IsComplete,
            errorMessage = prog.ErrorMessage,
            redirectUrl = prog.RedirectUrl
        });
    }

    [HttpGet]
    public IActionResult Upload()
    {
        bool ollamaOn = _localLlmVlmService?.IsEnabled ?? false;
        return View(new PdfUploadViewModel
        {
            ActiveGeminiModel = GetActiveModelName(),
            ExtractionMode = ExtractionMode.TokenSaver,
            UseOllama = ollamaOn,
            OllamaEnabled = ollamaOn
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleOllama(bool enable, CancellationToken cancellationToken)
    {
        if (_localLlmVlmService == null)
        {
            return Json(new { enabled = false, reachable = false, modelReady = false, model = "qwen2.5vl:3b", message = "Ollama service is not registered." });
        }

        if (!enable)
        {
            _localLlmVlmService.SetRuntimeEnabled(false);
            return Json(new
            {
                enabled = false,
                reachable = false,
                modelReady = false,
                model = _localLlmVlmService.ActiveVisionModel,
                activeModelLabel = GetActiveModelName(),
                message = "Ollama turned OFF (dormant — will not run with extractions)."
            });
        }

        var (reachable, modelReady, msg) = await _localLlmVlmService.EnsureRunningAndStatusAsync(startIfStopped: true, cancellationToken);
        bool active = reachable && modelReady;
        _localLlmVlmService.SetRuntimeEnabled(active);

        return Json(new
        {
            enabled = active,
            reachable,
            modelReady,
            model = _localLlmVlmService.ActiveVisionModel,
            activeModelLabel = GetActiveModelName(),
            message = msg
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

            var storedFileName = $"{Guid.NewGuid():N}_{Path.GetFileName(file.FileName)}";
            var fullPath = Path.Combine(uploadFolder, storedFileName);

            await using (var stream = new FileStream(fullPath, FileMode.Create))
            {
                await file.CopyToAsync(stream, cancellationToken);
            }

            var imageFolder = GetImageFolderForStoredFile(storedFileName);

            bool allowOllama = model.UseOllama ||
                               model.ExtractionMode == ExtractionMode.LocalAi ||
                               (_localLlmVlmService?.IsEnabled ?? false);
            if (allowOllama && _localLlmVlmService != null)
            {
                var status = await _localLlmVlmService.EnsureRunningAndStatusAsync(startIfStopped: true, cancellationToken);
                if (status.Reachable && status.ModelReady)
                {
                    _localLlmVlmService.SetRuntimeEnabled(true);
                }
            }

            PdfExtractionResult extraction;
            try
            {
                extraction = await _extractionService.ExtractAsync(
                    fullPath,
                    model.ExtractionMode,
                    imageFolder,
                    jobId,
                    null,
                    cancellationToken,
                    allowOllama);
            }
            catch
            {
                TryDeleteFileAndImages(fullPath, imageFolder);
                throw;
            }

            if (extraction.Status == "Error")
            {
                TryDeleteFileAndImages(fullPath, imageFolder);
                warnings.Add($"Failed to process '{file.FileName}': {extraction.Notes}");
                continue;
            }

            if (_correctionMemory != null)
            {
                await _correctionMemory.ApplyEnabledRulesAsync(extraction.Pages, cancellationToken);
            }

            var rawText = BuildRawTextFromPages(extraction.Pages, extraction.RawText);

            var record = new PdfDocumentRecord
            {
                OriginalFileName = Path.GetFileName(file.FileName),
                StoredFileName = storedFileName,
                FileSizeBytes = file.Length,
                PageCount = extraction.PageCount,
                ExtractionMethod = extraction.ExtractionMethod,
                Status = extraction.Status,
                UploadedAtUtc = DateTime.UtcNow,
                RawExtractedText = rawText,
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

            _db.PdfDocuments.Add(record);
            await _db.SaveChangesAsync(cancellationToken);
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
    public async Task<IActionResult> Index(string? searchQuery, string? filterStatus, CancellationToken cancellationToken)
    {
        var allDocs = await _db.PdfDocuments
            .OrderByDescending(d => d.UploadedAtUtc)
            .ToListAsync(cancellationToken);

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

        var vm = new PdfListViewModel
        {
            Documents = filtered.ToList(),
            SearchQuery = searchQuery,
            FilterStatus = filterStatus ?? "All",
            TotalFiles = allDocs.Count,
            TotalPages = allDocs.Sum(d => d.PageCount),
            AiProcessedCount = allDocs.Count(d =>
                d.ExtractionMethod.Contains("Ai", StringComparison.OrdinalIgnoreCase) ||
                !d.ModelUsed.Equals("Local (PdfPig)", StringComparison.OrdinalIgnoreCase))
        };

        return View(vm);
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

        var vm = new PdfDetailsViewModel
        {
            Document = doc,
            Pages = pages,
            ActiveGeminiModel = doc.ActiveGeminiModel ?? GetActiveModelName(),
            CorrectionRules = _correctionMemory != null
                ? await _correctionMemory.GetAllRulesAsync(cancellationToken)
                : new List<CorrectionRule>()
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
    public async Task<IActionResult> ExportCsv(int id, bool excludeStruck = false, CancellationToken cancellationToken = default)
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

        var bytes = _exportService.ExportToCsv(pages, excludeStruck: excludeStruck, includePageHeaders: false);
        var csvName = $"{Path.GetFileNameWithoutExtension(doc.OriginalFileName)}_extracted.csv";
        return File(bytes, "text/csv; charset=utf-8", csvName);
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
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(findText))
        {
            TempData["Warning"] = "Rule text cannot be empty.";
            return RedirectToAction(nameof(Details), new { id = docId });
        }

        _db.CorrectionRules.Add(new CorrectionRule
        {
            RuleType = ruleType,
            ColumnFilter = string.IsNullOrWhiteSpace(columnFilter) ? null : columnFilter.Trim(),
            FindText = findText.Trim(),
            ReplaceWith = replaceWith,
            Enabled = true,
            CreatedAtUtc = DateTime.UtcNow
        });
        await _db.SaveChangesAsync(cancellationToken);

        int hits = await ApplyCorrectionsAndSaveDocumentAsync(docId, cancellationToken);
        TempData["Success"] = $"Saved Correction Memory rule and applied {hits} fix(es) to this document.";
        return RedirectToAction(nameof(Details), new { id = docId });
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
            ? $"Re-applied Correction Memory rules: {hits} cell(s) updated."
            : "All enabled Correction Memory rules checked — no further changes needed.";
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task<int> ApplyCorrectionsAndSaveDocumentAsync(int docId, CancellationToken cancellationToken)
    {
        if (_correctionMemory == null) return 0;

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

        int hits = await _correctionMemory.ApplyEnabledRulesAsync(pages, cancellationToken);
        if (hits > 0)
        {
            doc.PageTextsJson = JsonSerializer.Serialize(pages);
            doc.RawExtractedText = BuildRawTextFromPages(pages, doc.RawExtractedText);
            await _db.SaveChangesAsync(cancellationToken);
        }
        return hits;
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
