namespace PdfSolverMvc.Models;

public enum ExtractionMode
{
    NativeOnly = 1, // Local only (PdfPig + Tesseract OCR)
    TokenSaver = 2, // Local first, AI when quality checks flag issues
    FullAi = 3      // AI only (Gemini on every page; error on failure)
}
