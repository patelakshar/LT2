# Windows 11 (Intel i7-9700 / 16GB RAM / 2GB GPU) CPU-Optimized Setup for PdfSolverMvc
$ErrorActionPreference = "Stop"

Write-Host "=== 1. Creating local Python venv (PyMuPDF + pdfplumber + img2table + RapidOCR ONNX + OpenCV) ===" -ForegroundColor Cyan
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$appRoot = Split-Path -Parent $scriptDir
$venvPath = Join-Path $appRoot ".venv"

if (-not (Test-Path $venvPath)) {
    python -m venv $venvPath
}
$pyExe = Join-Path $venvPath "Scripts\python.exe"
& $pyExe -m pip install --upgrade pip
& $pyExe -m pip install -r (Join-Path $scriptDir "requirements.txt")

Write-Host "=== 2. Pre-caching lightweight ONNX OCR models (~15MB, runs fast on CPU) ===" -ForegroundColor Cyan
& $pyExe -c "from rapidocr import RapidOCR; RapidOCR()"

Write-Host "Setup complete! Optional Ollama VLM model (~3.2GB, off by default until toggled in UI): ollama pull qwen2.5vl:3b" -ForegroundColor Yellow
Write-Host "Start PdfSolverMvc cleanly with: dotnet run --urls http://localhost:5050" -ForegroundColor Green
