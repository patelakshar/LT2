using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

public record PdfExtractionResult(
    int PageCount,
    string RawText,
    List<PdfPageContent> Pages,
    string ExtractionMethod,
    string Status,
    string? Notes,
    ExtractionMode Mode,
    string? ActiveGeminiModel,
    string ModelUsed = "Local (PdfPig)",
    int InputTokens = 0,
    int OutputTokens = 0,
    int ThinkingTokens = 0,
    int TotalTokens = 0)
{
    public string RawExtractedText => RawText;
}

public interface IPdfExtractionService
{
    Task<PdfExtractionResult> ExtractAsync(
        string pdfFilePath,
        ExtractionMode mode = ExtractionMode.TokenSaver,
        string? imageOutputDirectory = null,
        string? jobId = null,
        IProgress<(int Page, int Total)>? progress = null,
        CancellationToken cancellationToken = default,
        int? vendorTemplateId = null);
}
