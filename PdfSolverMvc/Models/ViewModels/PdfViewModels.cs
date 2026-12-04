using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Models.ViewModels;

public class PdfUploadViewModel
{
    [Required(ErrorMessage = "Please select at least one PDF file.")]
    [Display(Name = "PDF Files")]
    public List<IFormFile> Files { get; set; } = new();

    [Display(Name = "Extraction Mode")]
    public ExtractionMode ExtractionMode { get; set; } = ExtractionMode.TokenSaver;

    [Display(Name = "Run Ollama Local VLM")]
    public bool UseOllama { get; set; }

    public bool OllamaEnabled { get; set; }

    public string ActiveGeminiModel { get; set; } = "gemini-3.8-flash";
}

public class PdfListViewModel
{
    public List<PdfDocumentRecord> Documents { get; set; } = new();
    public string? SearchQuery { get; set; }
    public string? FilterStatus { get; set; }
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
}
