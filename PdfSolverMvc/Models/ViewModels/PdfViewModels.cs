using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;
using PdfSolverMvc.Models;
using PdfSolverMvc.Services;

namespace PdfSolverMvc.Models.ViewModels;

public class PdfUploadViewModel
{
    [Required(ErrorMessage = "Please select at least one PDF file.")]
    [Display(Name = "PDF Files")]
    public List<IFormFile> Files { get; set; } = new();

    [Display(Name = "Extraction Mode")]
    public ExtractionMode ExtractionMode { get; set; } = ExtractionMode.TokenSaver;

    public string ActiveGeminiModel { get; set; } = "gemini-3.8-flash";

    [Display(Name = "Vendor Template (Non-AI)")]
    public int? SelectedTemplateId { get; set; }

    public List<VendorTemplate> AvailableTemplates { get; set; } = new();
    public int EnabledToolRulesCount { get; set; }
}

public class PdfListViewModel
{
    public List<PdfDocumentRecord> Documents { get; set; } = new();
    public string? SearchQuery { get; set; }
    public string? FilterStatus { get; set; }
    public string? ToolFilter { get; set; }
    public string? ComplexityFilter { get; set; }
    public List<string> AvailableTools { get; set; } = new();
    public Dictionary<int, (int ComplexityScore, string ToolsText, double? Confidence)> DocumentInsights { get; set; } = new();
    public int TotalFiles { get; set; }
    public int TotalPages { get; set; }
    public int AiProcessedCount { get; set; }
}

public class PdfDetailsViewModel
{
    public PdfDocumentRecord Document { get; set; } = new();
    public List<PdfPageContent> Pages { get; set; } = new();
    public string ActiveGeminiModel { get; set; } = "gemini-3.8-flash";
    public List<CorrectionRule> CorrectionRules { get; set; } = new();
    public List<VendorTemplate> VendorTemplates { get; set; } = new();
    public List<ToolRoutingRule> ToolRules { get; set; } = new();
    public SmartMemoryService.SmartMemoryReport? SmartMemoryAudit { get; set; }
    public List<SmartMemoryService.PendingRuleSuggestion> PendingSuggestions { get; set; } = new();
    public SmartMemoryService.DocumentComplexityAssessment? ComplexityAssessment { get; set; }
}
