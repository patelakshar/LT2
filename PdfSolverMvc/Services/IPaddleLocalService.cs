namespace PdfSolverMvc.Services;

public sealed record ExcludedPdfImageRegion(
    double BoundsLeft,
    double BoundsBottom,
    double BoundsWidth,
    double BoundsHeight,
    double PageWidth,
    double PageHeight);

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

    Task<PaddlePageExtractionResult> ExtractPageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        IReadOnlyList<ExcludedPdfImageRegion>? excludedRegions,
        CancellationToken cancellationToken = default) =>
        ExtractPageAsync(pdfFilePath, zeroBasedPageIndex, cancellationToken);

    Task<PaddlePageExtractionResult> ExtractZoneAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        ExcludedPdfImageRegion targetZone,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new PaddlePageExtractionResult(false, string.Empty, new(), 0f, "OCR Zone Skipped"));
}
