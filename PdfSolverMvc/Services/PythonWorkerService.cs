using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PdfSolverMvc.Services;

// Cross-platform deterministic Python (PyMuPDF + pdfplumber) verification & extraction worker.
// Works offline on macOS (.venv/bin/python) and Windows 11 (.venv\Scripts\python.exe).
public sealed class PythonWorkerService
{
    public sealed record PythonPageAudit(
        bool Available,
        int WordCount,
        List<string> Tokens,
        List<PdfPigStrikethroughService.StrikeSegment> Strikes,
        List<List<List<string>>> Tables,
        double CoveragePercent,
        List<string> MissingSampleTokens,
        string? Error = null,
        List<List<string>>? OcrRows = null,
        string? OcrText = null);

    private static readonly Regex TokenSplitRegex = new(@"[^\w\.\-\/#°]+", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly ILogger<PythonWorkerService> _logger;
    private readonly string _contentRoot;
    private readonly string? _configuredPython;

    public PythonWorkerService(
        ILogger<PythonWorkerService> logger,
        IWebHostEnvironment? env = null,
        IConfiguration? configuration = null)
    {
        _logger = logger;
        _contentRoot = ResolveContentRoot(env?.ContentRootPath);
        _configuredPython = configuration?["Python:ExecutablePath"];
    }

    public PythonWorkerService()
        : this(Microsoft.Extensions.Logging.Abstractions.NullLogger<PythonWorkerService>.Instance)
    {
    }

    public bool IsAvailable => ResolvePythonExecutable() != null && ResolveScriptPath() != null;

    public async Task<PythonPageAudit> AnalyzePageAsync(
        string? pdfFilePath,
        int oneBasedPageNumber,
        CancellationToken cancellationToken = default,
        bool includeTables = false,
        bool includeOcrTables = false)
    {
        if (string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
        {
            return EmptyUnavailable("PDF file not found");
        }

        var pythonExe = ResolvePythonExecutable();
        var scriptPath = ResolveScriptPath();
        if (pythonExe == null || scriptPath == null)
        {
            return EmptyUnavailable("Python worker environment not configured");
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add(pdfFilePath);
            psi.ArgumentList.Add(oneBasedPageNumber.ToString());
            if (includeTables)
            {
                psi.ArgumentList.Add("--tables");
            }
            if (includeOcrTables)
            {
                psi.ArgumentList.Add("--ocr-tables");
            }

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return EmptyUnavailable("Could not launch Python worker");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(includeOcrTables ? 50 : 25));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                _logger.LogDebug("Python worker exited with {Code}: {Err}", proc.ExitCode, stderr);
                return EmptyUnavailable(string.IsNullOrWhiteSpace(stderr) ? "Empty Python worker output" : stderr.Trim());
            }

            var parsed = JsonSerializer.Deserialize<PythonEnginePayload>(stdout, JsonOptions);
            if (parsed is not { Ok: true })
            {
                return EmptyUnavailable(parsed?.Error ?? "Python worker returned ok=false");
            }

            var strikes = (parsed.Strikes ?? new List<PythonStrike>())
                .Select(s => new PdfPigStrikethroughService.StrikeSegment(
                    s.Left,
                    s.Right,
                    s.CenterY,
                    Math.Max(0.4, s.Height),
                    string.IsNullOrWhiteSpace(s.ColorHex) ? "#000000" : s.ColorHex,
                    false))
                .ToList();

            var tokens = parsed.Tokens ?? new List<string>();
            return new PythonPageAudit(
                true,
                parsed.WordCount > 0 ? parsed.WordCount : tokens.Count,
                tokens,
                strikes,
                parsed.Tables ?? new List<List<List<string>>>(),
                100.0,
                new List<string>(),
                null,
                parsed.OcrRows,
                parsed.OcrText);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Python worker failed on {File} page {Page}", pdfFilePath, oneBasedPageNumber);
            return EmptyUnavailable(ex.Message);
        }
    }

    public static (double CoveragePercent, List<string> MissingSamples) EvaluateCoverage(
        IReadOnlyList<string> pythonTokens,
        IEnumerable<List<string>> extractedRows)
    {
        var refTokens = TokenizeWords(pythonTokens);
        if (refTokens.Count == 0) return (100.0, new List<string>());

        var extFreq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in extractedRows)
        {
            foreach (var cell in row)
            {
                if (string.IsNullOrWhiteSpace(cell)) continue;
                foreach (var tok in TokenizeSingle(cell.Replace("~~", "")))
                {
                    extFreq[tok] = extFreq.TryGetValue(tok, out int n) ? n + 1 : 1;
                }
            }
        }

        int matched = 0;
        var missing = new List<string>();
        foreach (var tok in refTokens)
        {
            if (extFreq.TryGetValue(tok, out int count) && count > 0)
            {
                extFreq[tok] = count - 1;
                matched++;
            }
            else if (missing.Count < 8)
            {
                missing.Add(tok);
            }
        }

        double pct = Math.Round((matched * 100.0) / Math.Max(1, refTokens.Count), 1);
        return (pct, missing);
    }

    private string? ResolvePythonExecutable()
    {
        if (!string.IsNullOrWhiteSpace(_configuredPython) && File.Exists(_configuredPython))
        {
            return _configuredPython;
        }

        string[] venvCandidates =
        [
            Path.Combine(_contentRoot, ".venv", "bin", "python"),
            Path.Combine(_contentRoot, ".venv", "Scripts", "python.exe"),
            Path.Combine(_contentRoot, "..", ".venv", "bin", "python"),
            Path.Combine(_contentRoot, "..", ".venv", "Scripts", "python.exe")
        ];
        foreach (var path in venvCandidates)
        {
            if (File.Exists(path)) return Path.GetFullPath(path);
        }

        return null;
    }

    private string? ResolveScriptPath()
    {
        string[] candidates =
        [
            Path.Combine(_contentRoot, "PythonWorker", "pdf_python_engine.py"),
            Path.Combine(AppContext.BaseDirectory, "PythonWorker", "pdf_python_engine.py")
        ];
        foreach (var path in candidates)
        {
            if (File.Exists(path)) return Path.GetFullPath(path);
        }

        return null;
    }

    private static string ResolveContentRoot(string? explicitRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot) && Directory.Exists(explicitRoot))
        {
            return explicitRoot;
        }

        foreach (var seed in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(seed);
            for (int depth = 0; depth < 7 && dir != null; depth++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "PythonWorker", "pdf_python_engine.py")))
                {
                    return dir.FullName;
                }
                var subMvc = Path.Combine(dir.FullName, "PdfSolverMvc");
                if (File.Exists(Path.Combine(subMvc, "PythonWorker", "pdf_python_engine.py")))
                {
                    return subMvc;
                }
            }
        }

        return Directory.GetCurrentDirectory();
    }

    private static List<string> TokenizeWords(IReadOnlyList<string> words)
    {
        var list = new List<string>(words.Count);
        foreach (var w in words) list.AddRange(TokenizeSingle(w));
        return list;
    }

    private static List<string> TokenizeSingle(string text)
    {
        var list = new List<string>();
        foreach (var part in TokenSplitRegex.Split(text))
        {
            var t = part.Trim();
            if (t.Length > 0 && t.Any(char.IsLetterOrDigit)) list.Add(t);
        }
        return list;
    }

    private static PythonPageAudit EmptyUnavailable(string? error = null) =>
        new(false, 0, new List<string>(), new List<PdfPigStrikethroughService.StrikeSegment>(), new List<List<List<string>>>(), 100.0, new List<string>(), error);

    private sealed class PythonEnginePayload
    {
        public bool Ok { get; set; }
        public int WordCount { get; set; }
        public List<string>? Tokens { get; set; }
        public List<PythonStrike>? Strikes { get; set; }
        public List<List<List<string>>>? Tables { get; set; }
        public List<List<string>>? OcrRows { get; set; }
        public string? OcrText { get; set; }
        public string? Error { get; set; }
    }

    private sealed class PythonStrike
    {
        public double Left { get; set; }
        public double Right { get; set; }
        public double CenterY { get; set; }
        public double Height { get; set; }
        public string? ColorHex { get; set; }
    }
}
