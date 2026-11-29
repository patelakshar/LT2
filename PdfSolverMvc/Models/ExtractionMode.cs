namespace PdfSolverMvc.Models;

/// <summary>
/// Specifies the extraction strategy for PDF content.
/// </summary>
public enum ExtractionMode
{
    /// <summary>
    /// Native extraction only: PdfPig + Tesseract OCR. No AI tokens used.
    /// </summary>
    NativeOnly = 1,

    /// <summary>
    /// Token-saver mode (default): Native extraction first, calls Gemini AI only when quality checks flag issues.
    /// </summary>
    TokenSaver = 2,

    /// <summary>
    /// Full AI mode: Runs Gemini on every page for maximum accuracy.
    /// </summary>
    FullAi = 3
}
