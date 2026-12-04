namespace PdfSolverMvc.Models;

public enum ExtractionMode
{
    NativeOnly = 1, // Local Only (PdfPig + PaddleOCR)
    TokenSaver = 2, // Smart Auto: PdfPig + PaddleOCR locally, then Gemini (or Ollama if enabled) when needed
    FullAi = 3,     // Cloud AI only (Gemini on every page; error if key missing)
    LocalAi = 4     // Local Ollama VLM & LLM verification on every page (zero cloud calls)
}
