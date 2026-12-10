using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PdfSolverMvc.Services;

// Wrapper around PythonWorker/python_worker.py (PyMuPDF + pdfplumber + RapidOCR + Img2Table +
// OnnxTR + optional Surya/Chandra VLM OCR) for CropBox-accurate words, ruled tables, and scanned OCR.
public sealed class PythonWorkerService
{
    public sealed record PythonWordBox(double Left, double Right, double Bottom, double Top, string Text);

    public sealed record PythonPageData(
        int PageNumber,
        int WordCount,
        bool HasLattice,
        List<string> Tokens,
        List<PythonWordBox> Words,
        List<List<string>> TableRows,
        List<string>? OcrEnginesUsed = null,
        double? AvgConfidence = null);

    public sealed record PythonDocumentResult(
        bool Available,
        long ElapsedMs,
        Dictionary<int, PythonPageData> Pages,
        string? Error = null);

    public sealed record PythonCapabilitiesResult(
        bool Available,
        Dictionary<string, bool> Engines,
        Dictionary<string, string> Modes,
        string? Error = null);

    private sealed record WorkerResponseDto(
        bool Available,
        int PageCount,
        long ElapsedMs,
        List<PythonPageData>? Pages,
        string? Error);

    private sealed record CapabilitiesResponseDto(
        bool Available,
        Dictionary<string, bool>? Engines,
        Dictionary<string, string>? Modes,
        string? Error);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly ILogger<PythonWorkerService> _logger;
    private readonly string _workerDir;
    private readonly object _capsLock = new();
    private PythonCapabilitiesResult? _cachedCapabilities;

    public PythonWorkerService(ILogger<PythonWorkerService> logger, IWebHostEnvironment? env = null)
    {
        _logger = logger;
        _workerDir = ResolveWorkerDir(env?.ContentRootPath);
    }

    public PythonWorkerService()
        : this(Microsoft.Extensions.Logging.Abstractions.NullLogger<PythonWorkerService>.Instance)
    {
    }

    public bool IsAvailable => ResolvePythonExecutable() != null && ResolveScriptPath() != null;

    public PythonCapabilitiesResult GetCapabilities()
    {
        lock (_capsLock)
        {
            if (_cachedCapabilities != null)
            {
                return _cachedCapabilities;
            }
        }

        if (!IsAvailable)
        {
            return new PythonCapabilitiesResult(false, new(), new(), "PythonWorker venv not found.");
        }

        try
        {
            var (stdout, stderr) = RunProcessSync(new[] { "--capabilities" }, TimeSpan.FromSeconds(15));
            if (string.IsNullOrWhiteSpace(stdout))
            {
                return new PythonCapabilitiesResult(false, new(), new(), stderr);
            }

            int jsonStart = stdout.IndexOf('{');
            var payloadJson = jsonStart > 0 ? stdout[jsonStart..] : stdout;
            var dto = JsonSerializer.Deserialize<CapabilitiesResponseDto>(payloadJson, JsonOptions);
            if (dto == null || !dto.Available || dto.Engines == null)
            {
                return new PythonCapabilitiesResult(false, new(), new(), dto?.Error ?? stderr);
            }

            var result = new PythonCapabilitiesResult(
                true,
                new Dictionary<string, bool>(dto.Engines, StringComparer.OrdinalIgnoreCase),
                dto.Modes != null
                    ? new Dictionary<string, string>(dto.Modes, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

            lock (_capsLock)
            {
                _cachedCapabilities = result;
            }
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to probe Python capabilities.");
            return new PythonCapabilitiesResult(false, new(), new(), ex.Message);
        }
    }

    public async Task<PythonPageData?> ExtractPageAsync(
        string? pdfFilePath,
        int oneBasedPageNumber,
        CancellationToken cancellationToken = default)
    {
        var res = await ExtractPagesAsync(pdfFilePath, new[] { oneBasedPageNumber }, cancellationToken);
        return res.Available && res.Pages.TryGetValue(oneBasedPageNumber, out var pg) ? pg : null;
    }

    public Task<PythonDocumentResult> ExtractPagesAsync(
        string? pdfFilePath,
        IReadOnlyList<int>? oneBasedPageNumbers = null,
        CancellationToken cancellationToken = default)
        => RunDocumentWorkerAsync(pdfFilePath, oneBasedPageNumbers, useOcr: false, cancellationToken);

    public Task<PythonDocumentResult> ExtractOcrPagesAsync(
        string? pdfFilePath,
        IReadOnlyList<int> oneBasedPageNumbers,
        CancellationToken cancellationToken = default)
        => RunDocumentWorkerAsync(pdfFilePath, oneBasedPageNumbers, useOcr: true, cancellationToken);

    private async Task<PythonDocumentResult> RunDocumentWorkerAsync(
        string? pdfFilePath,
        IReadOnlyList<int>? oneBasedPageNumbers,
        bool useOcr,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
        {
            return new PythonDocumentResult(false, 0, new(), "PDF file not found.");
        }

        var pyBin = ResolvePythonExecutable();
        var scriptPath = ResolveScriptPath();
        if (pyBin == null || scriptPath == null)
        {
            return new PythonDocumentResult(false, 0, new(), "PythonWorker venv or python_worker.py not found.");
        }

        try
        {
            var args = new List<string> { pdfFilePath };
            if (oneBasedPageNumbers is { Count: > 0 })
            {
                args.Add("--pages");
                args.Add(string.Join(",", oneBasedPageNumbers.Distinct()));
            }
            if (useOcr)
            {
                args.Add("--ocr");
            }

            int pageBudget = Math.Max(1, oneBasedPageNumbers?.Count ?? 1);
            var timeout = useOcr
                ? TimeSpan.FromSeconds(Math.Clamp(60 + pageBudget * 8, 90, 240))
                : TimeSpan.FromSeconds(75);

            var (stdout, stderr, timedOut) = await RunProcessAsync(pyBin, scriptPath, args, timeout, cancellationToken);
            if (timedOut)
            {
                return new PythonDocumentResult(false, 0, new(), "Python worker timed out.");
            }
            if (string.IsNullOrWhiteSpace(stdout))
            {
                return new PythonDocumentResult(false, 0, new(), string.IsNullOrWhiteSpace(stderr) ? "Python worker returned empty output." : stderr);
            }

            int jsonStart = stdout.IndexOf('{');
            var payloadJson = jsonStart > 0 ? stdout[jsonStart..] : stdout;
            var dto = JsonSerializer.Deserialize<WorkerResponseDto>(payloadJson, JsonOptions);
            if (dto == null || !dto.Available || dto.Pages == null)
            {
                return new PythonDocumentResult(false, dto?.ElapsedMs ?? 0, new(), dto?.Error ?? stderr);
            }

            var dict = new Dictionary<int, PythonPageData>(dto.Pages.Count);
            foreach (var pg in dto.Pages)
            {
                dict[pg.PageNumber] = pg;
            }
            return new PythonDocumentResult(true, dto.ElapsedMs, dict);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Python worker execution skipped/failed.");
            return new PythonDocumentResult(false, 0, new(), ex.Message);
        }
    }

    private (string StdOut, string StdErr) RunProcessSync(IEnumerable<string> scriptArgs, TimeSpan timeout)
    {
        var pyBin = ResolvePythonExecutable()!;
        var scriptPath = ResolveScriptPath()!;
        var psi = CreateStartInfo(pyBin, scriptPath, scriptArgs);
        using var proc = Process.Start(psi);
        if (proc == null)
        {
            return (string.Empty, "Failed to start Python worker.");
        }
        var outStr = proc.StandardOutput.ReadToEnd();
        var errStr = proc.StandardError.ReadToEnd();
        if (!proc.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (string.Empty, "Python capability probe timed out.");
        }
        return (outStr.Trim(), errStr.Trim());
    }

    private static async Task<(string StdOut, string StdErr, bool TimedOut)> RunProcessAsync(
        string pyBin,
        string scriptPath,
        IEnumerable<string> scriptArgs,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var psi = CreateStartInfo(pyBin, scriptPath, scriptArgs);
        using var proc = Process.Start(psi);
        if (proc == null)
        {
            return (string.Empty, "Failed to start Python worker.", false);
        }

        var outTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        var errTask = proc.StandardError.ReadToEndAsync(cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (string.Empty, "Timed out", true);
        }

        return ((await outTask).Trim(), (await errTask).Trim(), false);
    }

    private static ProcessStartInfo CreateStartInfo(string pyBin, string scriptPath, IEnumerable<string> scriptArgs)
    {
        var psi = new ProcessStartInfo(pyBin)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add(scriptPath);
        foreach (var arg in scriptArgs)
        {
            psi.ArgumentList.Add(arg);
        }
        return psi;
    }

    private string? ResolvePythonExecutable()
    {
        var venvPy = Path.Combine(_workerDir, ".venv", "bin", "python");
        if (File.Exists(venvPy)) return venvPy;

        var venvWinPy = Path.Combine(_workerDir, ".venv", "Scripts", "python.exe");
        if (File.Exists(venvWinPy)) return venvWinPy;

        return null;
    }

    private string? ResolveScriptPath()
    {
        var script = Path.Combine(_workerDir, "python_worker.py");
        return File.Exists(script) ? script : null;
    }

    private static string ResolveWorkerDir(string? contentRoot)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(contentRoot))
        {
            candidates.Add(Path.Combine(contentRoot, "PythonWorker"));
        }
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "PythonWorker"));
        candidates.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "PdfSolverMvc", "PythonWorker")));
        candidates.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "PythonWorker")));

        foreach (var dir in candidates)
        {
            if (Directory.Exists(dir)) return dir;
        }
        return candidates[0];
    }
}
