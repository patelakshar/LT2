# PdfSolverMvc (`LT2`) — Engineering PDF, Datasheet & Strikethrough Extractor

A **.NET 11** web application for extracting tables, two-panel engineering datasheets, crossed-out revisions (`~~text~~`), scanned PDFs, and embedded logos/images into clean web grids, `.csv`, `.xlsx` Excel files (with real pictures embedded), and `.txt`.

---

## 1. What It Does (In Simple Words)

- **Reads Digital PDFs (`PdfPig`)**: Extracts tables, 2-panel API 610 datasheets, units (`360` | `mm`), radio symbols (`○` / `◎`), and vector strikethrough lines cleanly without losing columns.
- **Reads Scanned PDFs Offline (`PaddleOCR`)**: Uses built-in offline **PaddleOCR** (with **OpenCvSharp4** internally for scan straightening, colored red/blue strike detection, and strike cleaning) with zero Python or cloud setup.
- **Places Real Logos & Images**: Saves embedded `.png` logos/drawings directly into their exact matching cell in **Web Details** and **Excel (`.xlsx`)** exports — no `[IMG: ...]` placeholder clutter.
- **Optional AI Fallback (`Gemini` or `Ollama`)**: Use Google **Gemini** in the cloud or run **Ollama (`qwen2.5vl:3b`)** locally via an on-demand **Run Ollama** toggle (Ollama stays **OFF** by default so your PC stays fast).

---

## 2. Only the Essential Tools Used (Versions, Why, How, Where)

| Tool / Library | Version | Why It Is Used | How It Works | Where in Project |
| :--- | :--- | :--- | :--- | :--- |
| **.NET 11 SDK (ASP.NET Core MVC)** | `11.0` (`11.0.100`) | Runs the web app, controllers, background extraction, UI views, and built-in Excel/CSV exporters on Windows & Mac. | Serves Upload, Registry List, Details Grid, `.csv`/`.xlsx`/`.txt` exports on port `5050`. | `PdfSolverMvc/Program.cs`, `Controllers/PdfController.cs`, `Services/ExportService.cs`, `Views/` |
| **EF Core + SQLite** | `11.0.0` (`SQLite 3.53.4`) | Stores uploaded PDF data, extracted tables, token stats, and custom correction rules locally in a single file. | Automatically creates and updates `pdfsolver.db` on startup. | `Data/AppDbContext.cs`, `Models/PdfDocumentRecord.cs`, `Services/CorrectionMemoryService.cs` |
| **PdfPig (`UglyToad.PdfPig`)** | `0.1.16` | Main offline engine for digital PDFs, bordered grids, datasheets, and vector strikethrough detection. | Reads character boxes, drawn borders, strike segments, and embedded PNGs locally. | `Services/PdfExtractionService.cs`, `Services/PdfDatasheetExtractor.cs`, `Services/PdfPigGridExtractor.cs`, `Services/PdfPigStrikethroughService.cs` |
| **Sdcb.PaddleOCR** *(uses `OpenCvSharp4 4.11.0` & `PDFtoImage 4.1.0` internally)* | `3.3.1` (`EnglishV5` + `SLANet`) | Main offline OCR + table engine for scanned/image-only pages with zero Python or cloud needed. | Renders scanned pages, straightens tilted images + detects red/blue strikes via internal OpenCV, and rebuilds table cells offline. | `Services/PaddleLocalService.cs`, `Services/OpenCvVerificationService.cs` |
| **Ollama + `qwen2.5vl:3b`** *(Optional, OFF by default)* | `Ollama 0.34.4` (`qwen2.5vl:3b`) | Optional 100% local Vision/Language AI when you want offline AI on complex layouts. | Stays **OFF** until you flip **Run Ollama** ON in the UI or select Mode `4`. Talks to `http://localhost:11434`. | `Services/LocalLlmVlmService.cs`, `Views/Pdf/Upload.cshtml`, `Views/Shared/_Layout.cshtml` |
| **Google Gemini Vision API** *(Optional)* | `gemini-3.8-flash` (fallback: `3.5-flash`, `3-flash-preview`) | Optional cloud AI for severely damaged scans or AI-only mode; supports multiple API keys + token tracking. | Sends rendered page images via HTTPS when Mode `2` needs help or Mode `3` is selected. | `Services/GeminiService.cs` |
| **xUnit** | `2.9.2` | Verifies datasheet alignment, strikethrough rules, PaddleOCR, Ollama, CSV, and Excel image placement automatically. | Runs all **61** automated tests with `dotnet test`. | `PdfSolverMvc.Tests/PdfExtractionTests.cs` |

---

## 3. How the 4 Extraction Modes & PaddleOCR Work

| Mode | Name in UI | How It Runs |
| :--- | :--- | :--- |
| **`2` (Default)** | **Smart Hybrid Auto (Local Fast + Gemini Token Saver)** | Uses local **`PdfPig` + `PaddleOCR`** first; only calls **Gemini** (or **Ollama** if toggled ON) when quality checks spot a complex/broken page. |
| **`3`** | **Gemini AI Only (Every Page)** | Uses **Google Gemini** on every page. |
| **`1`** | **Local Only (`PdfPig + PaddleOCR`)** | 100% offline using only **`PdfPig`** (digital pages) and **`PaddleOCR`** (scanned pages) — zero cloud, zero Ollama. |
| **`4`** | **Run Ollama Local AI (`qwen2.5vl:3b` Every Page)** | 100% offline AI reading every page through Ollama (requires toggling **Run Ollama** ON in UI and having `qwen2.5vl:3b` pulled). |

### How PaddleOCR Runs Automatically
- On **scanned or image-only PDFs** (fewer than 15 selectable characters) or garbled pages in **Mode 1** or **Mode 2**, `PdfExtractionService` automatically calls `PaddleLocalService`.
- Before OCR runs, internal `OpenCvSharp4` straightens skewed scans and removes horizontal strike bars so digits remain accurate while still marking struck values as `~~text~~`.
- Documents processed with PaddleOCR can be filtered on **2. List Information** using **`Local PaddleOCR`**.

---

## 4. Complete Setup From Starting (Windows 11 & macOS)

### Step 1: Install Base Tools
1. **Git**: [https://git-scm.com/downloads](https://git-scm.com/downloads)
2. **.NET 11 SDK** (`11.0.100`+): [https://dotnet.microsoft.com/download](https://dotnet.microsoft.com/download)

Verify in terminal/PowerShell:
```bash
dotnet --version
```

### Step 2: Clone the Repository
```bash
git clone https://github.com/patelakshar/LT2.git
cd LT2
```

### Step 3: Install & Set Up Ollama + `qwen2.5vl:3b` (Optional — For Mode 4 / Local AI Toggle)
1. **Install Ollama**:
   - **Windows 11**: Download from [https://ollama.com/download/windows](https://ollama.com/download/windows) **or** run:
     ```powershell
     winget install Ollama.Ollama
     ```
   - **macOS**: Download from [https://ollama.com/download/mac](https://ollama.com/download/mac) **or** run:
     ```bash
     brew install --cask ollama
     ```
2. **Start Ollama** (open the Ollama app, or run in terminal):
   ```bash
   ollama serve
   ```
3. **Pull the Vision Model (`~3.2 GB`, once per PC)** and verify:
   ```bash
   ollama pull qwen2.5vl:3b
   ollama list
   ```
4. **Use Inside the Web App**: Ollama stays **OFF** when you start the app. To run it, switch **Run Ollama (`qwen2.5vl:3b`)** **ON** on the Upload page or inside the top **AI & Ollama** button.

### Step 4: Configure Gemini API Keys (Optional — For Cloud Modes 2 / 3)
Create **`PdfSolverMvc/appsettings.Development.json`** *(gitignored so keys are never pushed)*:

```json
{
  "Gemini": {
    "Enabled": true,
    "ApiKeys": [
      "YOUR_FIRST_GEMINI_API_KEY",
      "YOUR_SECOND_GEMINI_API_KEY"
    ],
    "Model": "gemini-3.8-flash",
    "FallbackModel": "gemini-3.5-flash",
    "FallbackModels": [
      "gemini-3.5-flash",
      "gemini-3-flash-preview"
    ]
  },
  "Ollama": {
    "Enabled": false,
    "BaseUrl": "http://localhost:11434",
    "VisionModel": "qwen2.5vl:3b",
    "TextModel": "qwen2.5vl:3b"
  }
}
```

### Step 5: Run the App & Tests
```bash
# Run the web app
cd PdfSolverMvc
dotnet run --urls http://localhost:5050
```
Open **`http://localhost:5050`** in your browser (`GET /health` returns `{ "status": "ok" }`).

To run all automated tests from the root folder (`LT2/`):
```bash
dotnet test PdfSolverMvc.sln
```
