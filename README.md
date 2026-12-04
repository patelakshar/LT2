# PdfSolverMvc (`LT2`) — Engineering PDF, Datasheet & Strikethrough Extractor

An all-in-one **.NET 11** web app with an offline **Python + Computer Vision + PaddleOCR** helper engine (plus optional **Local Ollama AI** or **Google Gemini Cloud AI**) built for L&T Energy Hydrocarbon engineering documents.

It reads messy technical PDFs — like **API 610 pump datasheets**, **piping material specification (PMS) tables**, **scanned CAD drawings**, **revision sheets with crossed-out text**, and **documents with company logos/images** — and turns them into clean web tables, `.csv` spreadsheets, `.xlsx` Excel workbooks (with real embedded pictures!), and `.txt` files.

---

## Table of Contents

1. [What Problem Does This Solve? (In Very Simple Words)](#1-what-problem-does-this-solve-in-very-simple-words)
2. [How Everything Works Together (Step-by-Step)](#2-how-everything-works-together-step-by-step)
3. [The 4 Extraction Modes (Which One to Choose)](#3-the-4-extraction-modes-which-one-to-choose)
4. [How PaddleOCR Is Used & When It Runs](#4-how-paddleocr-is-used--when-it-runs)
5. [Complete List of Every Tool & Version (Why, How, Where)](#5-complete-list-of-every-tool--version-why-how-where)
6. [Complete Setup From Starting (Step-by-Step: .NET + Python + Ollama + Gemini)](#6-complete-setup-from-starting-step-by-step-net--python--ollama--gemini)
7. [Project Folder Map (Where Every File Lives)](#7-project-folder-map-where-every-file-lives)
8. [Built-In Smart Features & Fixes](#8-built-in-smart-features--fixes)

---

## 1. What Problem Does This Solve? (In Very Simple Words)

Normal PDF-to-Excel tools break on engineering PDFs because:
- **Tables don't have clean boxes**: Technical datasheets use dotted fill lines (`.....`), two side-by-side panels (Left column + Right column), or split headers across rows.
- **Crossed-out (strikethrough) text gets lost**: Engineers cross out old values with red, blue, or black lines. Normal copy-paste loses which numbers were deleted. This app detects struck text and marks it cleanly as `~~deleted value~~`, and lets you export **with** or **without** crossed-out items.
- **Scanned PDFs have no selectable text**: Image-only scans fail completely in plain text readers, so local OCR + table AI is needed.
- **Company logos & embedded images disappear**: Instead of leaving ugly `[IMG: P1-IMG1]` placeholders in cells, this app extracts real `.png` images and puts them into the **exact matching table cell** in both the browser preview and the downloaded Excel `.xlsx` file.
- **Teams have different computers**: This setup works smoothly on **both Windows 11 (Intel i7-9700 / 16 GB RAM)** and **macOS (Apple Silicon M-series)** without needing a big GPU.

---

## 2. How Everything Works Together (Step-by-Step)

When you upload a PDF, the app reads it page by page using a **multi-tool team**. Each tool checks the previous tool's work so nothing is missed.

```mermaid
flowchart TD
    Upload["User Uploads PDF (Upload.cshtml -> PdfController)"] --> CheckMode{"Which Mode?"}
    CheckMode -->|"Mode 3: Gemini AI Only"| GeminiOnly["Google Gemini Vision AI -> Table Grid"]
    CheckMode -->|"Mode 1, 2, or 4"| VectorCheck["Read PDF Text & Lines (PdfPig + OpenCvSharp4 + PyMuPDF)"]

    VectorCheck --> HasText{"Enough Selectable Text?"}
    HasText -->|"Yes (Digital PDF)"| DigitalParse["Smart Layout Parser (PdfDatasheetExtractor / PdfPigGridExtractor / pdfplumber)"]
    HasText -->|"No (Scanned / Garbled)"| LocalOcr["Offline OCR & Tables: Python img2table + RapidOCR ONNX -> fallback Sdcb.PaddleOCR (English V5 + SLANet)"]

    DigitalParse --> QualityAudit["Cross-Check Word Coverage (Python PyMuPDF)"]
    LocalOcr --> QualityAudit

    QualityAudit -->|"Looks Good (>= 92%-96% coverage)"| ApplyRules["Apply Correction Memory Rules & Attach Real Images"]
    QualityAudit -->|"Low Coverage & Mode 2 / 4"| FallbackAI{"Which AI Is Active?"}

    FallbackAI -->|"Ollama Toggled ON or Mode 4"| OllamaAI["Local Ollama Vision/LLM (qwen2.5vl:3b on localhost:11434)"]
    FallbackAI -->|"Gemini Configured & Mode 2"| GeminiAI["Google Gemini Vision AI (gemini-3.8-flash fallback chain)"]
    FallbackAI -->|"No AI / Mode 1"| ApplyRules

    OllamaAI --> ApplyRules
    GeminiAI --> ApplyRules
    GeminiOnly --> ApplyRules

    ApplyRules --> SaveDb["Save Results in SQLite (pdfsolver.db) & Extracted PNGs"]
    SaveDb --> Output["View in Browser / Export CSV / Export Excel .xlsx (with Pictures) / Export TXT"]
```

### Plain-English Summary of What Happens on Every Page:
1. **Read digital letters & strike lines**: C# (`PdfPig`) reads every single letter and its `(X, Y)` box on the page. At the same time, Computer Vision (`OpenCvSharp4`) renders the page image to catch **red/blue colored strike lines** and borders, and Python (`PyMuPDF`) double-checks thin strokes and vector paths.
2. **Choose the right table builder**:
   - If the page looks like a **two-panel numbered engineering datasheet** (like Hyosung API 610 pump sheets), `PdfDatasheetExtractor` aligns Left and Right panels, separates values and units (`360` | `mm`), keeps inline clause text together, and lifts dropped values back onto their parent lines.
   - If the page is a **bordered table** (like L&T Piping Material Specs / PMS), `PdfPigGridExtractor` locks text tightly inside row/column borders.
   - If the page is **scanned or garbled**, Python (`img2table` + `RapidOCR` on CPU) reads the image in ~3–5 seconds per page. If Python `.venv` isn't set up OR returns sparse text (`< 8` words), **C# `Sdcb.PaddleOCR` (`EnglishV5` + `SLANet`)** automatically steps in completely offline!
3. **Check for missing words**: The app compares its extracted table words against Python (`PyMuPDF`).
4. **Call AI only if needed (or when requested)**:
   - Heavy **Ollama** stays **100% OFF** at startup so your PC stays fast and responsive, until you click the **Run Ollama** toggle in the UI.
   - **Gemini Cloud AI** (optional) only runs on pages that still look broken (in Mode 2) or on every page (in Mode 3).
5. **Attach real images & save**: Logos/drawings are saved as `.png` files, linked directly into their exact grid cell in Web Details and `.xlsx` Excel exports (no `[IMG: ...]` text clutter in cells), and saved in `pdfsolver.db`.

---

## 3. The 4 Extraction Modes (Which One to Choose)

On the **Upload** page (`Pdf/Upload`), you pick one of 4 modes:

| Mode | Name in UI | When to Use It | Internet Needed? |
| :--- | :--- | :--- | :--- |
| **`2` (Default)** | **1) Smart Hybrid Auto (Local Fast + Gemini Token Saver)** | Best for daily work. Uses fast free local tools first (`PdfPig`, `Python`, `OpenCV`, `RapidOCR`, `PaddleOCR`); sends a page to Gemini AI **only** if quality checks spot missing text or complex scans (or uses Ollama if you switched it ON). | Only if Gemini triggers on a hard page |
| **`3`** | **2) Gemini AI Only (Every Page)** | Sends **every page** straight to Google Gemini Vision AI. Useful for badly distorted scans when you have Gemini API keys. | Yes |
| **`1`** | **3) Fast Local Only (PdfPig + Python + RapidOCR + PaddleOCR)** | 100% offline, zero cloud API calls, zero Ollama. Great for confidential internal PDFs when you want maximum speed. | No (100% offline) |
| **`4`** | **4) Run Ollama Local AI (`qwen2.5vl:3b` Every Page)** | 100% offline AI reading every page through Ollama on your own machine. Requires toggling **Run Ollama** ON and having `qwen2.5vl:3b` pulled. | No (100% offline) |

> **Important Ollama Control**: Look at the **"AI & Ollama"** button in the top navigation bar or the **"Run Ollama (`qwen2.5vl:3b`)"** switch on the Upload page. By default (`Ollama:Enabled = false`), Ollama does **not** run or consume RAM/CPU in the background when the project starts. You turn it ON only when you want it.

---

## 4. How PaddleOCR Is Used & When It Runs

**PaddleOCR (`Sdcb.PaddleOCR 3.3.1` + `EnglishV5` + `EnglishMobileV2_SLANET`)** is built directly into the `.NET 11` C# application (`Services/PaddleLocalService.cs`). It needs **zero Python**, **zero internet**, and **zero API keys**.

### Why We Use PaddleOCR
1. **Works out-of-the-box without Python**: Even if someone runs only `dotnet run` without setting up Python `.venv`, `PaddleLocalService` is already bundled inside NuGet packages for both **Windows (`win64.mkl`)** and **Apple Silicon Mac (`osx-arm64`)**.
2. **Fixes tilted scans & strike bars before reading (`OpenCvSharp4`)**: Before OCR runs, `PaddleLocalService` calls `OpenCvVerificationService.PreprocessScanForOcr(...)` to straighten tilted pages (deskew) and clean horizontal strike lines out of letters so numbers don't turn into wrong characters.
3. **Remembers crossed-out text (`MarkStruckRegions`)**: It compares every OCR text box against detected strike bars and marks deleted cells as `~~value~~`.
4. **Rebuilds tables cleanly (`SLANet`)**: Runs `EnglishMobileV2_SLANET` (`PaddleOcrTableRecognizer`) to reconstruct HTML `<table>` cells with `colspan` merging, plus merges outer headers/notes around the table (`CombineTableAndOuterRegions`).

### When & Where PaddleOCR Triggers Automatically
- **On scanned/image-only pages** (under 15 selectable digital letters) in **Mode 1 (`Fast Local Only`)** or **Mode 2 (`Smart Hybrid Auto`)** when:
  - Python `img2table + RapidOCR` is not configured, OR
  - Python `img2table + RapidOCR` fails or extracts sparse text (`< 8` words).
- **On garbled/large-image hybrid pages** (lines 345–376 of `Services/PdfExtractionService.cs`) when Python `img2table + RapidOCR` does not recover enough text.
- **How to see documents processed by PaddleOCR**: Open **2. List Information** in the web UI and choose **`Local PaddleOCR`** in the status dropdown (`Pdf/Index?filterStatus=PaddleLocal` or `HybridLocal`). You can also view its status in the top **AI & Ollama** modal (`PaddleOCR (English V5 + SLANet): Built-In Offline Fallback`).

---

## 5. Complete List of Every Tool & Version (Why, How, Where)

Below is every single framework, library, Python package, CLI tool, and AI model currently used in this repository — with the **exact tested version**, **why** we chose it, **how** it works, and **where** it lives. *(Unused external C++ CLI wrappers like Poppler `pdftotext` have been removed so the app has zero macOS/Linux-only C++ CLI dependencies.)*

### A. Core Web App, UI & Database

| Tool / Package | Exact Version | Why We Used It | How It Works | Where in Project |
| :--- | :--- | :--- | :--- | :--- |
| **.NET SDK & ASP.NET Core MVC** | `.NET 11.0` (`11.0.100`) | Runs the whole web server, APIs, background tasks, and UI pages fast on both Windows and Mac. | Serves MVC routes (`Upload`, `Index`, `Details`, `ToggleOllama`, exports, progress polling) on port `5050`. | `PdfSolverMvc/PdfSolverMvc.csproj`, `Program.cs`, `Controllers/PdfController.cs` |
| **Entity Framework Core + SQLite** | `11.0.0` (bundled `SQLite 3.53.4`) | Saves uploaded PDF records, extracted tables, token counts, and custom correction rules without needing an external database server. | Creates and auto-migrates a single local file `pdfsolver.db` on app startup. | `Data/AppDbContext.cs`, `Models/PdfDocumentRecord.cs`, `Models/CorrectionRule.cs` |
| **Bootstrap + Bootstrap Icons** | `5.3.3` & `1.11.3` | Gives clean tables, badges, modals, progress bars, and responsive layout with zero Node/Webpack build setup. | Loaded in the shared Razor layout across Upload, List, and Details views. | `Views/Shared/_Layout.cshtml`, `Views/Pdf/*.cshtml`, `wwwroot/css/site.css` |
| **Built-in OpenXML Excel Engine** | Built-in C# (`System.IO.Compression.ZipArchive`) | Creates real `.xlsx` workbooks with embedded `.png` logos, strikethrough styling (`<strike/>`), red/blue font colors, and proper column/row sizes — with zero paid/heavy Excel libraries. | Writes valid OpenXML `sheet*.xml`, `styles.xml`, `drawing*.xml`, and `xl/media/*.png` inside a ZIP archive. Points-to-EMU sizing (`1 pt = 12700 EMU`). | `Services/ExportService.cs`, `Services/ExcelExportService.cs` |
| **Built-in CSV & Text Exporters** | Built-in C# | Produces clean Excel-friendly UTF-8 CSV (with BOM) and readable plain text, with an option to hide crossed-out items. | Normalizes columns (`BuildNormalizedCsvRows`) and strips `~~struck~~` text cleanly if `excludeStruck=true`. | `Services/CsvExportService.cs`, `Controllers/PdfController.cs` |

---

### B. Digital PDF, Line & Vector Strikethrough Tools (C#)

| Tool / Package | Exact Version | Why We Used It | How It Works | Where in Project |
| :--- | :--- | :--- | :--- | :--- |
| **UglyToad.PdfPig** | `0.1.16` | Reads exact `(X, Y)` coordinates of every character, line, curve, rectangle, embedded image, and `/StrikeOut` annotation in digital PDFs completely offline. | Collects glyph bounding boxes, vector stroke segments, color hex values, and embedded images to build exact grids and detect letter-by-letter strikethroughs. | `Services/PdfExtractionService.cs`, `Services/PdfPigStrikethroughService.cs`, `Services/PdfPigGridExtractor.cs`, `Services/PdfDatasheetExtractor.cs`, `Services/PdfGridExtractor.cs` |
| **PDFtoImage + SkiaSharp + PDFium** | `PDFtoImage 4.1.0`, `SkiaSharp 2.88.8`, `PDFium 128.0.6569` | Turns any PDF page into a crisp PNG image in memory (for OpenCV, PaddleOCR, Ollama, or Gemini) without needing Adobe Acrobat. | Uses `PDFium` native engine (`macOS`, `Win32`, `Linux`) to render pages at 135–330 DPI into `SKBitmap` images. | `Services/OpenCvVerificationService.cs`, `Services/PaddleLocalService.cs`, `Services/GeminiService.cs`, `Services/LocalLlmVlmService.cs` |

---

### C. Local Computer Vision & C# Offline OCR

| Tool / Package | Exact Version | Why We Used It | How It Works | Where in Project |
| :--- | :--- | :--- | :--- | :--- |
| **OpenCvSharp4** (+ OS mini runtimes) | `OpenCvSharp4 4.11.0.20250507`, `Sdcb.OpenCvSharp4.mini.runtime.osx-arm64` & `.win-x64` `4.13.0.45` | Vector PDF lines miss some **colored pixel strikes** (red/blue CAD pens) and skewed scans. OpenCV catches what text readers cannot see. | 1) Converts rendered pages to HSV color space to detect red & blue strike lines; 2) finds horizontal/vertical table borders mathematically; 3) auto-straightens (deskews) tilted scans and cleans dark strike bars before OCR so text isn't misread. | `Services/OpenCvVerificationService.cs` |
| **Sdcb.PaddleOCR + PaddleInference** | `3.3.1` (`runtime.osx-arm64` & `runtime.win64.mkl` `3.3.1.70`, `Models.LocalV5 3.3.1`, `Models.Local 3.3.1`) | Built-in 100% offline C# OCR + table structure recognizer (`EnglishV5` + `EnglishMobileV2_SLANET`) with zero Python setup needed. | Runs locally on CPU to read scanned/tilted pages, reconstruct HTML `<table>` layouts via SLANet, and mark horizontal pixel strikes. | `Services/PaddleLocalService.cs`, `Services/IPaddleLocalService.cs` |

---

### D. Local Python Worker Engine (`PdfSolverMvc/.venv` — `Python 3.12.13`)

Why did we add a lightweight Python worker (`PythonWorker/pdf_python_engine.py`) alongside C#?
Because Python has strong open-source PDF table libraries (**PyMuPDF**, **pdfplumber**, **img2table**, **RapidOCR**) that run fast on **normal CPUs** (~350 MB RAM, ~3–5 seconds per scanned page) — ideal for both **Windows 11 i7-9700 (2 GB GPU)** and **Apple Mac**!

| Python Package | Installed Version (`pip`) | `requirements.txt` Spec | Why We Used It | How It Works | Where in Project |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **PyMuPDF (`pymupdf` / `fitz`)** | `2.2` (MuPDF `1.28.6`) | `>=1.25.0` | Fast PDF parser used to cross-check word lists and catch vector stroke lines/thin strike rectangles that differ from PdfPig. | Extracts sorted word boxes and `page.get_drawings()` line/rectangle coordinates, outputting clean UTF-8 JSON to C#. | `PythonWorker/pdf_python_engine.py`, called by `Services/PythonWorkerService.cs` |
| **pdfplumber** (+ `pdfminer.six`) | `0.11.11` (`pdfminer.six 20260107`) | `>=0.11.0` | Excels at line-based and text-aligned digital PDF tables where C# borders are implicit or tricky. | Runs `"vertical_strategy": "lines"` / `"horizontal_strategy": "lines"`, falling back to `"text"` strategy if no drawn lines exist. | `PythonWorker/pdf_python_engine.py` (`_extract_digital_tables`) |
| **img2table** | `2.0.0` | `>=2.0.0` | Reconstructs borderless and complex multi-column tables from both digital PDFs and scanned images. | Finds implicit rows/columns (`implicit_rows=True`, `implicit_columns=True`, `borderless_tables=True`) and pairs with RapidOCR for scanned tables. | `PythonWorker/pdf_python_engine.py` (`_extract_digital_tables`, `_extract_ocr_tables`) |
| **RapidOCR + ONNX Runtime** | `rapidocr 3.10.0`, `rapidocr-onnxruntime 1.4.4`, `onnxruntime 1.32.0` | `rapidocr>=3.0.0`, `onnxruntime>=1.20.0` | Lighter and faster on CPU than heavy deep-learning frameworks (~15 MB ONNX models vs several GB). | Primary offline OCR engine on scanned or garbled pages (`~200 DPI`). Returns cell grids or coordinate-clustered text rows. | `PythonWorker/pdf_python_engine.py` (`_extract_ocr_tables`) |
| **OpenCV Python + NumPy + Supporting Libs** | `opencv-python-headless 5.1.0.95`, `numpy 2.5.5`, `pillow 13.0.0`, `shapely 2.2.0`, `pypdfium2 5.15.2` | `opencv-python-headless>=4.10.0`, `numpy>=2.0.0` | Supporting image/geometry libraries required under the hood by `img2table` and `RapidOCR` to crop boxes and detect table intersections cleanly on headless servers. | Processes rendered page PNG bytes and calculates geometry intersections without needing a display/GUI. | `PdfSolverMvc/.venv`, `PythonWorker/requirements.txt` |

---

### E. AI Engines (Local Ollama + Cloud Gemini) & Testing

| Tool / Model | Exact Version | Why We Used It | How It Works | Where in Project |
| :--- | :--- | :--- | :--- | :--- |
| **Ollama + `qwen2.5vl:3b`** *(Optional, OFF by default)* | `Ollama 0.34.4`, Model `qwen2.5vl:3b` (`3.2 GB`) | Lets you run a real **local Vision + Language AI** on your own computer with zero cloud data leaving your network — without slowing down normal app startup. | Connects over HTTP to `http://localhost:11434`. Stays **dormant (`Ollama:Enabled = false`)** until you flip the **Run Ollama** toggle ON in the UI or run Mode `4`. | `Services/LocalLlmVlmService.cs`, `appsettings.json`, `Views/Shared/_Layout.cshtml`, `Views/Pdf/Upload.cshtml` |
| **Google Gemini Vision REST API** *(Optional)* | Models: `gemini-3.8-flash` → `gemini-3.5-flash` → `gemini-3-flash-preview` | High accuracy on heavily damaged scans or complex unknown layouts when you want cloud AI fallback. | Rotates automatically across multiple configured API keys (`Gemini:ApiKeys`) and falls back through the model chain if a key hits quota limits; tracks prompt/output/thinking tokens per document. | `Services/GeminiService.cs`, `Services/IGeminiService.cs` |
| **xUnit + Microsoft.NET.Test.Sdk** | `xunit 2.9.2`, `xunit.runner.visualstudio 2.8.2`, `Microsoft.NET.Test.Sdk 17.12.0` | Verifies every PDF parser rule, datasheet alignment fix, strikethrough rule, CSV/Excel export, image anchor, PaddleOCR, and OpenCV edge case automatically. | Runs **61** automated unit and integration tests via `dotnet test`. | `PdfSolverMvc.Tests/PdfSolverMvc.Tests.csproj`, `PdfSolverMvc.Tests/PdfExtractionTests.cs` |

---

## 6. Complete Setup From Starting (Step-by-Step: .NET + Python + Ollama + Gemini)

Follow these steps from a brand-new computer (**Windows 11** or **macOS**):

### Step 1: Install Base Tools (Once Per Computer)
1. **Git**: [https://git-scm.com/downloads](https://git-scm.com/downloads)
2. **.NET 11 SDK** (`11.0.100` or newer): [https://dotnet.microsoft.com/download](https://dotnet.microsoft.com/download)
3. **Python 3.12+**: [https://www.python.org/downloads/](https://www.python.org/downloads/)
   - **Windows 11 Tip**: Check the box **"Add python.exe to PATH"** at the bottom of the Python installer!

Verify both work in your terminal:
```bash
dotnet --version
python --version   # or python3 --version on macOS
```

---

### Step 2: Clone the Repository
```bash
git clone https://github.com/patelakshar/LT2.git
cd LT2
```

---

### Step 3: Set Up the Local Python Engine (Once Per Computer)

**On Windows 11 (PowerShell):**
```powershell
powershell -ExecutionPolicy Bypass -File .\PdfSolverMvc\PythonWorker\setup_windows.ps1
```

**On macOS / Linux (Terminal):**
```bash
cd PdfSolverMvc
python3 -m venv .venv
.venv/bin/python -m pip install --upgrade pip
.venv/bin/python -m pip install -r PythonWorker/requirements.txt
.venv/bin/python -c "from rapidocr import RapidOCR; RapidOCR()"
cd ..
```
*(This creates `PdfSolverMvc/.venv` and caches the ~15 MB RapidOCR ONNX models so scanned PDFs work 100% offline. Even without Step 3, built-in C# **PaddleOCR** still runs offline scans!)*

---

### Step 4: Install & Set Up Ollama + `qwen2.5vl:3b` (Optional — For Local Vision AI)

You only need this if you want to use **Mode 4 (`Run Ollama Local AI`)** or toggle **Run Ollama** ON in the UI for 100% offline AI without Gemini.

#### A. Install Ollama
- **On Windows 11**:
  1. Download and run the official installer from [https://ollama.com/download/windows](https://ollama.com/download/windows), **OR** install via PowerShell (`winget`):
     ```powershell
     winget install Ollama.Ollama
     ```
  2. Close and reopen PowerShell after installation so `ollama` is on your `PATH`.
- **On macOS**:
  1. Download the `.dmg`/`.zip` from [https://ollama.com/download/mac](https://ollama.com/download/mac) and drag Ollama to Applications, **OR** install via Homebrew:
     ```bash
     brew install --cask ollama
     ```

Verify Ollama is installed:
```bash
ollama --version
```

#### B. Start Ollama Service (If Not Already Running in Background)
- On **Windows/macOS**, opening the **Ollama desktop app** starts the background server on `http://localhost:11434` automatically.
- Or run it directly from terminal:
  ```bash
  ollama serve
  ```
  *(Leave that terminal open, and open a second terminal for the next commands.)*

#### C. Download & Verify the `qwen2.5vl:3b` Vision Model (`~3.2 GB`, Once Per Computer)
```bash
ollama pull qwen2.5vl:3b
```

Check that the model is saved locally:
```bash
ollama list
```
You should see `qwen2.5vl:3b` in the list.

*(Optional quick test in terminal — type `/bye` to exit):*
```bash
ollama run qwen2.5vl:3b "Say ready"
```

#### D. How to Run Ollama Inside the App
1. Start the web app (`Step 6` below) — **Ollama starts OFF by default** (`Ollama:Enabled = false`), so it won't slow down your laptop.
2. When you want to use it, either:
   - Toggle **"Run Ollama (`qwen2.5vl:3b`)"** **ON** directly on the **1. PDF Upload** page, **OR**
   - Click **"AI & Ollama"** in the top-right navbar and press **Run Ollama** (the app will also try launching `ollama serve` automatically if stopped).
3. Choose **Mode 4** (`Run Ollama Local AI (qwen2.5vl:3b Every Page)`) or **Mode 2** (`Smart Hybrid Auto`) and upload your PDF!

---

### Step 5: Add Gemini API Keys (Optional — For Cloud Modes 2 / 3)
Create a file named **`PdfSolverMvc/appsettings.Development.json`** *(it is gitignored, so your secret keys never go to GitHub)*:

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
  },
  "Python": {
    "Enabled": true
  }
}
```
*(You can also pass keys via environment variables `GEMINI_API_KEYS` or `GEMINI_API_KEY`.)*

---

### Step 6: Start & Run the Web App
```bash
cd PdfSolverMvc
dotnet run --urls http://localhost:5050
```
Open your browser and go to: **`http://localhost:5050`**  
Health check endpoint: `GET http://localhost:5050/health`

---

### Step 7: Run Automated Tests
From the root folder (`LT2/`):
```bash
dotnet test PdfSolverMvc.sln
```
*(Runs all 61 unit & integration tests cleanly.)*

---

## 7. Project Folder Map (Where Every File Lives)

```text
LT2/
├── PdfSolverMvc.sln                          # Main Visual Studio / .NET solution file
├── README.md                                 # This complete guide
├── .gitignore                                # Keeps API keys, DB, uploads, and Python .venv out of Git
│
├── PdfSolverMvc/                             # Main ASP.NET Core MVC Web Application
│   ├── Program.cs                            # App startup, SQLite init, DI registration, port & upload limits
│   ├── appsettings.json                      # Safe default settings (Ollama OFF, Python ON, Gemini model chain)
│   ├── appsettings.Development.json          # YOUR LOCAL API KEYS ONLY (gitignored - never pushed!)
│   ├── PdfSolverMvc.csproj                   # .NET 11 target & all NuGet package versions
│   │
│   ├── Controllers/
│   │   └── PdfController.cs                  # Web routes: Upload, Index, Details, ToggleOllama, Exports, Rules
│   │
│   ├── Data/
│   │   └── AppDbContext.cs                   # SQLite tables (PdfDocuments, CorrectionRules)
│   │
│   ├── Models/
│   │   ├── ExtractionMode.cs                 # Modes 1 (Local), 2 (Hybrid), 3 (Gemini AI), 4 (Ollama AI)
│   │   ├── PdfDocumentRecord.cs              # Document, page JSON, token stats, image coordinates
│   │   ├── CorrectionRule.cs                 # Saved custom find/replace & strike-override rules
│   │   └── ViewModels/PdfViewModels.cs       # Form & UI models
│   │
│   ├── PythonWorker/
│   │   ├── pdf_python_engine.py              # Offline Python worker (PyMuPDF + pdfplumber + img2table + RapidOCR)
│   │   ├── requirements.txt                  # Exact Python pip dependencies
│   │   └── setup_windows.ps1                 # One-click Windows 11 setup script for Python .venv
│   │
│   ├── Services/
│   │   ├── PdfExtractionService.cs           # Master brain orchestrating all engines, quality audits & images
│   │   ├── PdfDatasheetExtractor.cs          # Two-panel engineering datasheet parser (headers, units, radios, lifts)
│   │   ├── PdfPigGridExtractor.cs            # Bordered grid table extractor (with header merging & isolation)
│   │   ├── PdfPigStrikethroughService.cs     # Vector/annotation/pixel strikethrough detection & text cleanup
│   │   ├── PdfGridExtractor.cs               # Clean facade linking grid & strikethrough helpers
│   │   ├── OpenCvVerificationService.cs      # HSV red/blue strike detector, deskewing & morphological borders
│   │   ├── PythonWorkerService.cs            # Launches PythonWorker/.venv safely from C# and parses JSON
│   │   ├── PaddleLocalService.cs             # Offline C# Sdcb.PaddleOCR (English V5 + SLANet) fallback engine
│   │   ├── LocalLlmVlmService.cs             # On-demand Ollama VLM/LLM controller (dormant until UI toggle)
│   │   ├── GeminiService.cs                  # Multi-key Google Gemini REST client & layout analyzer
│   │   ├── CorrectionMemoryService.cs        # Applies saved engineering text/header/strike rules to extractions
│   │   ├── ExportService.cs                  # Native OpenXML .xlsx generator with real anchored PNG images
│   │   ├── CsvExportService.cs               # UTF-8 CSV builder (normalizes cols & handles excludeStruck)
│   │   ├── ExcelExportService.cs             # Thin DI wrapper around ExportService
│   │   └── ExtractionProgressTracker.cs      # Real-time page extraction progress state for UI polling
│   │
│   ├── Views/
│   │   ├── Shared/_Layout.cshtml             # Top L&T navbar, AI & Ollama control modal, Engine status badges
│   │   └── Pdf/
│   │       ├── Upload.cshtml                 # Drag & drop upload, 4-mode selector, Run Ollama switch, progress bar
│   │       ├── Index.cshtml                  # Document registry, search, engine/status filters, token counters
│   │       └── Details.cshtml                # Interactive table grid (real images in cells!), exports & rule editor
│   │
│   └── UploadedPdfs/                         # Runtime folder for uploaded PDFs & extracted PNG images (gitignored)
│
└── PdfSolverMvc.Tests/                       # Automated xUnit Test Suite (61 tests)
    ├── PdfSolverMvc.Tests.csproj
    └── PdfExtractionTests.cs                 # Unit & end-to-end datasheet/table/strike/CSV/Excel/image tests
```

---

## 8. Built-In Smart Features & Fixes

- **Real Embedded Logos & Images in Exact Positions**: Logos and illustrations are anchored directly inside their exact table cells in **Web Details** (`<img>`) and **Excel `.xlsx`** (`xl/drawings/*.xml` with proportional PDF-point-to-EMU sizing), with **zero** `[IMG: P1-IMG1]` placeholder text clutter.
- **Precision API 610 / Engineering Datasheet Alignment**:
  - Compacts empty spacer columns while keeping Left and Right zones aligned.
  - Reserving logo rows keeps company headers (`CENTRIFUGAL PUMPS`, `API 610 DATA SHEET`) directly beneath the logo.
  - Splits standalone values and units cleanly (`360` | `mm`, `3443` | `kW`, `700` | `m³/h`, `0` | `bar.g @` | `°C`) while keeping inline engineering clauses unbroken (`THREADED CONS FOR PIPELINE SERVICE & < 50°C (6.4.3.2)`).
  - Keeps clause numbers attached (`COUPLING:(7.2.3) (7.2.13.f)`), aligns radio bullets (`○ GROUT AND VENT HOLES` / `○ DRAIN CONNECTION`), and lifts orphan values (`N/A`, `NO`) back onto their parent rows.
- **Full Strikethrough Awareness**: Detects black, red, blue, diagonal, Bezier, and `/StrikeOut` PDF strikes plus OpenCV & PaddleOCR pixel strikes, formats them as `~~struck~~`, and lets you download `.csv` or `.xlsx` either **keeping** crossed-out revisions or **hiding** them (`excludeStruck=true`).
- **Correction Memory Rules**: Save repeatable find/replace, header rename, or forced strike rules directly on the Details page (`CorrectionMemoryService`) and re-apply them cleanly across pages.
- **Zero Background Bloat**: Ollama does not auto-launch when the server starts; toggle it ON from the UI only when needed.
