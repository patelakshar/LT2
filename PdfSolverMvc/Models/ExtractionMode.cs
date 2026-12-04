namespace PdfSolverMvc.Models;

public enum ExtractionMode
{
    NativeOnly = 1, // Local Deterministic (PdfPig + Python PyMuPDF/pdfplumber + OpenCV + Poppler + PaddleOCR)
    TokenSaver = 2, // Smart Auto: Local first, then Ollama Local VLM/LLM (or Gemini if configured) on complex/scanned pages
    FullAi = 3,     // Cloud AI only (Gemini on every page; error if key missing)
    LocalAi = 4     // 100% Local Python + Ollama VLM & LLM verification on every page (zero cloud calls)
}
