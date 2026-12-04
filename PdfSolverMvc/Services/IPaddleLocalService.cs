namespace PdfSolverMvc.Services;

public sealed record PaddlePageExtractionResult(
    bool Success,
    string Text,
    List<List<string>> TableRows,
    float AverageConfidence,
    string ExtractionType,
    string? Message = null);

public interface IPaddleLocalService
{
    Task<PaddlePageExtractionResult> ExtractPageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        CancellationToken cancellationToken = default);
}
