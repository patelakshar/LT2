namespace PdfSolverMvc.Models;

public enum ExtractionMode
{
    NativeOnly = 1,         // Local Standard: PdfPig + Poppler + Rust audit + PaddleOCR
    TokenSaver = 2,         // Smart Hybrid Auto: Multi-Tool Local + Gemini Rescue when needed
    FullAi = 3,             // Cloud AI only (Gemini on every page)
    MultiToolConsensus = 4  // Deep Multi-Tool Consensus (100% Offline: PdfPig + Poppler + Rust + Java PDFBox + PaddleOCR)
}
