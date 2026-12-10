using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PdfSolverMvc.Services;

// Fast pure-Rust (pdf_oxide, MIT/Apache-2.0) sidecar binary wrapper:
// audits all pages of large 500+ page PDFs in a single pass and recovers broken CMap/font pages offline.
public sealed class RustWorkerService
{
    public sealed record RustWordBox(double Left, double Right, double Bottom, double Top, string Text);

    public sealed record RustPageData(
        int PageNumber,
        int WordCount,
        List<string> Tokens,
        List<RustWordBox> Words,
        List<List<List<string>>> Tables,
        List<RustWordBox>? InspectorWords = null,
        List<List<List<string>>>? InspectorTables = null);

    public sealed record RustDocumentAudit(
        bool Available,
        int PageCount,
        long ElapsedMs,
        Dictionary<int, RustPageData> Pages,
        string? Error = null,
        string? InspectorPdfType = null);

    private static readonly Regex TokenSplitRegex = new(@"[^\w\.\-\/#°]+", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly ILogger<RustWorkerService> _logger;
    private readonly string _contentRoot;

    public RustWorkerService(ILogger<RustWorkerService> logger, IWebHostEnvironment? env = null)
    {
        _logger = logger;
        _contentRoot = ResolveContentRoot(env?.ContentRootPath);
    }

    public RustWorkerService()
        : this(Microsoft.Extensions.Logging.Abstractions.NullLogger<RustWorkerService>.Instance)
    {
    }

    public bool IsAvailable => ResolveBinaryPath() != null;
    public string? BinaryPath => ResolveBinaryPath();

    public Task<RustDocumentAudit> AuditDocumentAsync(string? pdfFilePath, CancellationToken cancellationToken = default) =>
        RunWorkerAsync(pdfFilePath, null, includeTables: false, cancellationToken);

    public async Task<RustPageData?> ExtractPageWithTablesAsync(
        string? pdfFilePath,
        int oneBasedPageNumber,
        CancellationToken cancellationToken = default)
    {
        var res = await RunWorkerAsync(pdfFilePath, new[] { oneBasedPageNumber }, includeTables: true, cancellationToken);
        return res.Available && res.Pages.TryGetValue(oneBasedPageNumber, out var pg) ? pg : null;
    }

    public async Task<Dictionary<int, RustPageData>> ExtractPagesWithTablesAsync(
        string? pdfFilePath,
        IReadOnlyList<int> oneBasedPageNumbers,
        CancellationToken cancellationToken = default)
    {
        if (oneBasedPageNumbers == null || oneBasedPageNumbers.Count == 0)
            return new Dictionary<int, RustPageData>();

        var res = await RunWorkerAsync(pdfFilePath, oneBasedPageNumbers, includeTables: true, cancellationToken);
        return res.Available ? res.Pages : new Dictionary<int, RustPageData>();
    }

    private async Task<RustDocumentAudit> RunWorkerAsync(
        string? pdfFilePath,
        IReadOnlyList<int>? targetPages,
        bool includeTables,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
        {
            return new RustDocumentAudit(false, 0, 0, new(), "PDF file not found");
        }

        var bin = ResolveBinaryPath();
        if (bin == null)
        {
            return new RustDocumentAudit(false, 0, 0, new(), "Rust worker binary not built");
        }

        try
        {
            var psi = new ProcessStartInfo(bin)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add(pdfFilePath);
            if (targetPages is { Count: 1 })
            {
                psi.ArgumentList.Add("--page");
                psi.ArgumentList.Add(targetPages[0].ToString());
            }
            else if (targetPages is { Count: > 1 })
            {
                psi.ArgumentList.Add("--pages");
                psi.ArgumentList.Add(string.Join(",", targetPages.Distinct()));
            }
            if (includeTables)
            {
                psi.ArgumentList.Add("--tables");
            }

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return new RustDocumentAudit(false, 0, 0, new(), "Failed to start Rust worker");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                _logger.LogDebug("Rust worker exited {Code}: {Err}", proc.ExitCode, stderr);
                return new RustDocumentAudit(false, 0, 0, new(), string.IsNullOrWhiteSpace(stderr) ? "Empty Rust output" : stderr.Trim());
            }

            var parsed = JsonSerializer.Deserialize<WorkerPayload>(stdout, JsonOptions);
            if (parsed is not { Ok: true })
            {
                return new RustDocumentAudit(false, 0, 0, new(), parsed?.Error ?? "Rust worker error");
            }

            var map = new Dictionary<int, RustPageData>();
            if (parsed.Pages != null)
            {
                foreach (var p in parsed.Pages)
                {
                    var words = (p.Words ?? new()).Select(w => new RustWordBox(w.Left, w.Right, w.Bottom, w.Top, w.Text ?? string.Empty)).ToList();
                    var inspectorWords = (p.InspectorWords ?? new())
                        .Select(w => new RustWordBox(w.Left, w.Right, w.Bottom, w.Top, w.Text ?? string.Empty))
                        .ToList();
                    map[p.PageNumber] = new RustPageData(
                        p.PageNumber,
                        p.WordCount,
                        p.Tokens ?? new(),
                        words,
                        p.Tables ?? new(),
                        inspectorWords,
                        p.InspectorTables ?? new());
                }
            }

            return new RustDocumentAudit(true, parsed.PageCount, parsed.ElapsedMs, map, null, parsed.InspectorPdfType);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Rust worker fallback skipped");
            return new RustDocumentAudit(false, 0, 0, new(), ex.Message);
        }
    }

    public static (double CoveragePercent, List<string> MissingSamples) EvaluateCoverage(
        IReadOnlyList<string>? rustTokens,
        IEnumerable<List<string>> extractedRows)
    {
        if (rustTokens == null || rustTokens.Count == 0)
        {
            return (100.0, new List<string>());
        }

        var srcSet = TokenizeNormalized(string.Join(" ", rustTokens));
        if (srcSet.Count == 0) return (100.0, new List<string>());

        var rowText = string.Join(" ", extractedRows.SelectMany(r => r).Select(c => c ?? string.Empty));
        var compactOur = Regex.Replace(
            rowText.Replace("~~", "").Replace("’’", "\"").Replace(" ", ""),
            @"[^\w\.\-\/#°""]+",
            "");
        var ourTokens = TokenizeNormalized(rowText);

        var missing = new List<string>();
        int matched = 0;
        foreach (var tok in srcSet)
        {
            if (ourTokens.Contains(tok) || compactOur.Contains(tok.Replace("’’", "\""), StringComparison.OrdinalIgnoreCase))
            {
                matched++;
            }
            else
            {
                missing.Add(tok);
            }
        }

        double pct = Math.Round((matched / (double)srcSet.Count) * 100.0, 1);
        return (pct, missing.Take(10).ToList());
    }

    private static HashSet<string> TokenizeNormalized(string text)
    {
        var clean = TokenSplitRegex.Replace(text.Replace("~~", " ").Replace("’’", "\""), " ");
        return clean.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('.', ',', ';', ':'))
            .Where(t => t.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private string? ResolveBinaryPath()
    {
        string exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "pdf_rust_worker.exe"
            : "pdf_rust_worker";

        string[] candidates =
        [
            Path.Combine(_contentRoot, "RustWorker", "target", "release", exeName),
            Path.Combine(_contentRoot, "RustWorker", "target", "debug", exeName),
            Path.Combine(_contentRoot, "RustWorker", "bin", exeName)
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string ResolveContentRoot(string? envRoot)
    {
        if (!string.IsNullOrWhiteSpace(envRoot) && Directory.Exists(Path.Combine(envRoot, "RustWorker")))
        {
            return envRoot;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            var direct = Path.Combine(dir.FullName, "RustWorker");
            if (Directory.Exists(direct)) return dir.FullName;

            var nested = Path.Combine(dir.FullName, "PdfSolverMvc", "RustWorker");
            if (Directory.Exists(nested)) return Path.Combine(dir.FullName, "PdfSolverMvc");

            dir = dir.Parent;
        }

        return envRoot ?? AppContext.BaseDirectory;
    }

    private sealed class WorkerPayload
    {
        public bool Ok { get; set; }
        public int PageCount { get; set; }
        public long ElapsedMs { get; set; }
        public string? InspectorPdfType { get; set; }
        public List<PagePayload>? Pages { get; set; }
        public string? Error { get; set; }
    }

    private sealed class PagePayload
    {
        public int PageNumber { get; set; }
        public int WordCount { get; set; }
        public List<string>? Tokens { get; set; }
        public List<WordPayload>? Words { get; set; }
        public List<List<List<string>>>? Tables { get; set; }
        public List<WordPayload>? InspectorWords { get; set; }
        public List<List<List<string>>>? InspectorTables { get; set; }
    }

    private sealed class WordPayload
    {
        public double Left { get; set; }
        public double Right { get; set; }
        public double Bottom { get; set; }
        public double Top { get; set; }
        public string? Text { get; set; }
    }
}
