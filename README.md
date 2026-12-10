# Smart PDF Document Extractor (`PdfSolverMvc`)

An automatic, self-learning **multi-engine PDF extraction web app** built with **.NET 11 (ASP.NET Core MVC + SQLite)** and powered in the background by **C#, Python, Rust, Java, and C++** tools.

Designed for **everyday non-technical users**: upload any PDF — datasheets, 200+ page engineering standards, tables, scanned documents, diagrams, or revision sheets with crossed-out text (`~~deleted~~`) — and download a complete, ready-to-use package (`.zip`, `.xlsx` Excel with real embedded images, clean `.md` Markdown, `.csv`, and extracted `.png` diagrams).

---

## 1. Simple 3-Step Experience (What the User Sees)

There are no complicated settings, technical buttons, or mode dropdowns on the screen. Everything runs automatically behind the scenes:

```mermaid
flowchart LR
    U["1. Upload\nDrop any PDF or batch of PDFs"] --> B["2. Automatic Background Engine\nReads text, tables, cross-outs, images &\nchecks every page automatically"]
    B --> D["3. My Documents & Download\nPreview clean pages, Markdown, Images\nand Download Everything (.zip)"]
```

- **Upload**: Drag and drop one or multiple PDFs and click **Upload & Extract**.
- **My Documents**: View your documents in clear status (**Ready** or **Please Check**), with **Complexity (`X / 10`)**, **Accuracy (`%`)**, **Tools Used**, and **AI Usage** (`100% Local` or exact page numbers).
- **Document Viewer**: Switch between **Document View** (with per-page **Tool**, **Complexity**, **Accuracy**, and **AI Used** badges + page filters), **Markdown (.md)**, **Crossed-Out Items**, **Images**, and the **Original PDF** side-by-side.

---

## 2. How the Project Works Behind the Scenes (Full Flowchart)

Whenever a PDF is uploaded, the system always prioritizes **fast, free, offline local tools first** and calls **Cloud Gemini AI** strictly as a last-resort backup (capped at a few stubborn pages with compact text) only when local engines cannot recover readable text:

```mermaid
flowchart TD
    Start(["PDF Uploaded / Re-processed"]) --> Split["Read Each Page Layout & Coordinates\n(PdfPig + CropBox Calibration)"]
    Split --> HasVec{"Does page have\nselectable digital text?"}

    HasVec -- "Yes (Digital PDF)" --> Layer1["Deterministic Extraction\n- Bordered & Borderless Tables\n- 2-Panel Datasheets (API 610 / PSM)\n- Vector Strikethrough Detection (~~text~~)\n- OpenCV Image, Diagram & CAD Detection"]
    HasVec -- "No (Scanned / Image Page)" --> LayerOCR

    Layer1 --> CrossCheck["Independent Background Audit\n- Rust Sidecar (pdf_oxide + pdf-inspector)\n- C++ Poppler (pdftotext)\n- Python (PyMuPDF + pdfplumber)\n- Java (Apache PDFBox + Tabula)"]
    CrossCheck --> ScoreVote{"Does another engine produce a\ncleaner table / higher accuracy?"}
    ScoreVote -- "Yes" --> UpgradeGrid["Upgrade Page Grid Automatically\n(Preserve ~~strikes~~ & image links)"]
    ScoreVote -- "No" --> QualityGate
    UpgradeGrid --> QualityGate

    LayerOCR["Local Offline OCR Stack\n- C# Sdcb.PaddleOCR + OpenCvSharp4\n- Python RapidOCR + Img2Table\n- Optional: OnnxTR, Surya OCR, Chandra OCR"] --> QualityGate

    QualityGate{"Still missing text or\n< 90% word accuracy?"}
    QualityGate -- "No (Clean! Zero AI Tokens Used)" --> MemoryPass
    QualityGate -- "Yes (Minimal-Token Budget)" --> GeminiRescue["Google Gemini Vision Rescue\n(Strict max 6 worst pages + compact prompt)\nFails over automatically across keys & models"]
    GeminiRescue --> MemoryPass

    MemoryPass["Self-Learning Correction Memory\n- Applies verified scoped rules\n- Auto-promotes safe patterns\n- Optional bounded self-heal (max 1-2 pages)"] --> Deliverables

    Deliverables["Ready Deliverable Outputs\n- Deliverable Bundle (.zip)\n- Formatted Excel (.xlsx with embedded PNGs)\n- Clean Markdown (.md + images folder)\n- Position-Exact CSV (.csv)"]
```

---

## 3. What Engines & Technologies We Built and Integrated

Every language and open-source tool has a specific strength. They work together automatically on each page:

| Layer | Technology / Library | Why It Is Included | Code Location |
| :--- | :--- | :--- | :--- |
| **Web App & Storage** | **.NET 11** (`ASP.NET Core MVC`, `EF Core`, `SQLite`) | Clean UI (**Upload** + **My Documents**), progress polling, background job control, local `pdfsolver.db` | `PdfSolverMvc/Controllers/`, `Models/`, `Views/`, `Data/` |
| **Core Digital PDF** | **PdfPig (`0.1.16`) + Custom Extractors** | Extracts clean text coordinates, 2-panel API 610 datasheets, PMS column grids, and hairline `~~strikethrough~~` vectors | `Services/PdfExtractionService.cs`, `PdfDatasheetExtractor.cs`, `PdfPigGridExtractor.cs`, `PdfPigStrikethroughService.cs` |
| **Computer Vision & Figures** | **OpenCvSharp4 (`4.13.0.45`) + PDFtoImage (`4.1.0`)** | Detects colored strikethrough revisions via HSV color space, boxes vector CAD/diagram regions (`Figure 1`), and skips duplicate OCR inside extracted images | `Services/OpenCvVerificationService.cs` |
| **Python Tables & GitHub OCR** | **PyMuPDF**, **pdfplumber**, **RapidOCR**, **Img2Table**, **OnnxTR**, **Surya OCR**, **Chandra OCR** | Reads explicit ruled lattice tables merged cleanly with prose (`PyMuPDF + pdfplumber`); rescues scanned pages locally using offline PP-OCRv3 (`RapidOCR`) + image table detection (`Img2Table`) + optional VLM backends (`OnnxTR`, Datalab `Surya`, `Chandra`) | `PdfSolverMvc/PythonWorker/python_worker.py`, `Services/PythonWorkerService.cs` |
| **Rust High-Speed Sidecar** | **Rust** (`pdf_oxide 0.3.78`, `pdf-inspector 1.27.2`) | Audits every page across 200–500+ page documents in milliseconds, catches broken font encodings (CMaps), and extracts alternative table layouts | `PdfSolverMvc/RustWorker/`, `Services/RustWorkerService.cs` |
| **Java Table Specialists** | **Apache PDFBox (`3.0.4`) + Tabula (`1.0.5`)** | Runs JVM lattice ruling-line & Nurminen stream table extraction independently in batches | `PdfSolverMvc/JavaWorker/`, `Services/JavaPdfBoxService.cs`, `Services/TabulaJavaService.cs` |
| **C++ Utilities** | **Poppler (`pdftotext`)** & **Tesseract OCR** | Independent C++ layout/word extractor (`-bbox-layout`) and cross-voting OCR when installed on the machine | `Services/PopplerService.cs`, `Services/TesseractService.cs` |
| **Offline C# Neural OCR** | **Sdcb.PaddleOCR (`3.3.1`)** | Built-in CPU/ARM64 offline OCR & table recognition for scanned PDFs with zero Python required | `Services/PaddleLocalService.cs` |
| **Minimal-Token Cloud Rescue** | **Google Gemini Vision API** *(optional)* | Acts purely as an accuracy-gated backup after local tools fail, using multi-key/multi-model failover and strict token caps | `Services/GeminiService.cs`, `Services/AiRuleLearnerService.cs`, `Services/SmartMemoryService.cs` |
| **Deliverable Exporters** | **Custom OpenXML / Markdown / Zip Builder** | Builds `.md` documents with readable tables & headings, `.xlsx` spreadsheets with PNG images sized in EMUs and struck-cell formatting, `.csv`, and full `.zip` deliverables | `Services/CsvExportService.cs`, `Services/ExportService.cs` |

---

## 4. Repository Folder Structure

```text
LT/
├── README.md                          # Project overview, flowcharts, and setup guide
├── PdfSolverMvc.sln                   # .NET solution file
├── .gitignore                         # Ignores secrets, DBs, builds, .venv, JARs & sample PDFs
├── PdfSolverMvc/                      # Main ASP.NET Core MVC web application
│   ├── Controllers/PdfController.cs   # Upload, Progress, Documents, Preview & Download routes
│   ├── Services/                      # Extraction orchestrators, exporters, OCR & AI rescue
│   ├── Views/
│   │   ├── Shared/_Layout.cshtml      # Minimal 2-link navbar (Upload + My Documents)
│   │   └── Pdf/
│   │       ├── Upload.cshtml          # Single dropzone upload page
│   │       ├── Index.cshtml           # My Documents dashboard
│   │       └── Details.cshtml         # Document View, Markdown, Crossed-Out, Images & PDF viewer
│   ├── PythonWorker/
│   │   ├── python_worker.py           # PyMuPDF, pdfplumber, RapidOCR, Img2Table, OnnxTR, Surya, Chandra
│   │   └── requirements.txt           # Python dependencies
│   ├── RustWorker/                    # Cargo crate wrapping pdf_oxide + pdf-inspector
│   └── JavaWorker/                    # PdfBoxWorker.java + Tabula/TabulaWorker.java
└── PdfSolverMvc.Tests/
    └── PdfExtractionTests.cs          # Automated xUnit suite (111+ tests)
```

---

## 5. Setup & Running Locally

### Prerequisites
- **.NET 11 SDK** (`net11.0`)
- **Python 3.10+** *(recommended for PyMuPDF, pdfplumber, RapidOCR & Img2Table)*
- Optional local accelerators (auto-detected if available on `PATH` or built in their folders):
  - **Poppler (`pdftotext`)**: `brew install poppler` (macOS) / Poppler on `PATH` (Windows)
  - **Rust (`cargo`)**: `cd PdfSolverMvc/RustWorker && cargo build --release`
  - **Java JDK (`javac` + `java`)**: place `pdfbox-app-3.0.4.jar` in `PdfSolverMvc/JavaWorker/` and compile `PdfBoxWorker.java` & `Tabula/TabulaWorker.java`

### 1. Set Up Python Worker (One Time)
```bash
cd PdfSolverMvc/PythonWorker
python3 -m venv .venv
source .venv/bin/activate        # Windows: .venv\Scripts\activate
pip install -r requirements.txt
```
> **Note on Surya OCR & Chandra OCR**: `RapidOCR` and `Img2Table` work **100% offline out-of-the-box** using lightweight bundled ONNX weights (~26 MB). `Surya OCR` and `Chandra OCR` remain in quiet standby until a local server (`llama-server` / `mlx_vlm.server` / `vLLM`) or endpoint (`SURYA_INFERENCE_URL` / `CHANDRA_VLLM_API_BASE`) is configured, so they never slow down or overload 8 GB laptops.

### 2. Optional: Configure Google Gemini API (For Stubborn Scans Only)
By default, `PdfSolverMvc/appsettings.json` has `"Enabled": false` so everything runs offline with zero keys.
To enable optional minimal-token cloud rescue on unreadable scans, create `PdfSolverMvc/appsettings.Development.json` (gitignored automatically):

```json
{
  "Gemini": {
    "Enabled": true,
    "ApiKeys": [ "YOUR_GEMINI_API_KEY" ],
    "Model": "gemini-3.8-flash",
    "FallbackModels": [ "gemini-3.5-flash", "gemini-3-flash-preview" ],
    "RenderDpi": 250,
    "MaxOutputTokens": 16384
  }
}
```

### 3. Run the Web App & Tests
```bash
# Run automated test suite from LT/ root
dotnet test PdfSolverMvc.sln

# Start the web app on http://localhost:5050
cd PdfSolverMvc
dotnet run --urls http://localhost:5050
```
Open **`http://localhost:5050`** in your browser — you will see only **Upload** and **My Documents**.
