# PdfSolverMvc

ASP.NET Core MVC (`.NET 11`) web application for extracting text, structured tables, and strikethrough/crossed-out rows from technical and scanned PDFs, saving results in SQLite, and exporting to CSV, Excel, or plain text.

## Features

- **Vector PDF & Table Extraction (`PdfPig`)**: Extracts selectable text, bordered tables, column grids, and preserves multi-column alignment.
- **Strikethrough Detection**: Detects vector strike lines, diagonal/Bezier strikes, `/StrikeOut` PDF annotations, and horizontal line crossouts in scanned images, formatting struck spans cleanly as `~~...~~`.
- **Scanned Page OCR (`PDFtoImage` + `Tesseract`)**: Renders scanned or low-text pages with preprocessing (grayscale, contrast normalization, noise cleanup, deskew, upscaling) and TSV reconstruction.
- **Multi-Key Gemini AI Integration**: Supports multiple Gemini API keys with automatic model fallback (`gemini-3.8-flash` -> `gemini-3.5-flash` -> `gemini-3-flash-preview`) across configured keys, plus token usage tracking.
- **Exports & Storage**: Persists extracted pages in SQLite (`pdfsolver.db` at runtime) and exports clean `.csv`, `.xlsx`, and `.txt` outputs with an option to include or exclude crossed-out values.

## Extraction Modes

1. **Local Only (`1`)**: Uses local `PdfPig` + `Tesseract` OCR on every page (0 AI tokens).
2. **Local + AI (`2`)**: Runs local extraction first and sends pages to Gemini Vision only when quality checks detect missing/garbled text or low OCR confidence.
3. **AI Only (`3`)**: Extracts every page with Gemini Vision and reports an error status instead of falling back locally if AI fails or no API key is configured.

## Tech Stack

- **Web & Tests**: ASP.NET Core MVC (`.NET 11`), `xUnit`
- **Database**: Entity Framework Core `Sqlite` (`11.0.0`)
- **PDF & OCR**: `PdfPig` (`0.1.16`), `PDFtoImage` (`4.1.0`), `Tesseract` (`5.2.0`)
- **AI**: Google Gemini `generateContent` REST API

## Project Structure

```text
.
├── PdfSolverMvc.sln
├── PdfSolverMvc/
│   ├── Controllers/PdfController.cs
│   ├── Data/AppDbContext.cs
│   ├── Models/
│   ├── Services/
│   │   ├── PdfExtractionService.cs
│   │   ├── PdfGridExtractor.cs
│   │   ├── PdfPigGridExtractor.cs
│   │   ├── PdfPigStrikethroughService.cs
│   │   ├── OcrService.cs
│   │   ├── GeminiService.cs
│   │   ├── CsvExportService.cs
│   │   ├── ExcelExportService.cs
│   │   └── ExportService.cs
│   ├── Views/
│   ├── wwwroot/
│   ├── Program.cs
│   └── appsettings.json
└── PdfSolverMvc.Tests/
    └── PdfExtractionTests.cs
```

## Setup & Run Locally

### 1. Prerequisites
- [.NET 11 SDK](https://dotnet.microsoft.com/download)
- Optional (for OCR on scanned PDFs): Place `eng.traineddata` at `PdfSolverMvc/tessdata/eng.traineddata` (or configure `Ocr:TessDataPath` in `appsettings.json`).

### 2. Configure Gemini API Keys (Optional)
Create `PdfSolverMvc/appsettings.Development.json` (gitignored so secrets are never pushed):

```json
{
  "Gemini": {
    "Enabled": true,
    "ApiKeys": [
      "YOUR_FIRST_GEMINI_API_KEY",
      "YOUR_SECOND_GEMINI_API_KEY"
    ],
    "Model": "gemini-3.8-flash",
    "FallbackModels": [
      "gemini-3.5-flash",
      "gemini-3-flash-preview"
    ]
  }
}
```

Alternatively, set `GEMINI_API_KEYS` (comma/semicolon/newline-separated) or `GEMINI_API_KEY` as environment variables.

### 3. Run the Web App

```bash
cd PdfSolverMvc
dotnet run --urls http://localhost:5050
```

Open `http://localhost:5050` in your browser. Health check endpoint: `GET /health`.

### 4. Run Tests

From the repository root:

```bash
dotnet test
```
