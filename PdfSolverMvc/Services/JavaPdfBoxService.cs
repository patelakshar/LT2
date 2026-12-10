using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PdfSolverMvc.Services;

// Wrapper around Apache PDFBox 3.0.4 (JavaWorker) for independent JVM text positioning
// and vector ruling-line lattice / column-stream table reconstruction.
public sealed class JavaPdfBoxService
{
    public sealed record JavaWordBox(double Left, double Right, double Bottom, double Top, string Text);

    public sealed record JavaPageData(
        int PageNumber,
        int WordCount,
        bool HasLattice,
        List<JavaWordBox> Words,
        List<List<string>> TableRows);

    public sealed record JavaDocumentResult(
        bool Available,
        long ElapsedMs,
        Dictionary<int, JavaPageData> Pages,
        string? Error = null);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex DotLeaderRegex = new(@"\.{4,}", RegexOptions.Compiled);

    private readonly ILogger<JavaPdfBoxService> _logger;
    private readonly string _workerDir;

    public JavaPdfBoxService(ILogger<JavaPdfBoxService> logger, IWebHostEnvironment? env = null)
    {
        _logger = logger;
        _workerDir = ResolveWorkerDir(env?.ContentRootPath);
    }

    public JavaPdfBoxService()
        : this(Microsoft.Extensions.Logging.Abstractions.NullLogger<JavaPdfBoxService>.Instance)
    {
    }

    public bool IsAvailable => ResolveJavaExecutable() != null && ResolveClasspath() != null;

    public async Task<JavaPageData?> ExtractPageAsync(
        string? pdfFilePath,
        int oneBasedPageNumber,
        CancellationToken cancellationToken = default)
    {
        var res = await ExtractPagesAsync(pdfFilePath, new[] { oneBasedPageNumber }, cancellationToken);
        return res.Available && res.Pages.TryGetValue(oneBasedPageNumber, out var pg) ? pg : null;
    }

    public async Task<JavaDocumentResult> ExtractPagesAsync(
        string? pdfFilePath,
        IReadOnlyList<int>? oneBasedPageNumbers = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
        {
            return new JavaDocumentResult(false, 0, new(), "PDF file not found.");
        }

        var javaBin = ResolveJavaExecutable();
        var classpath = ResolveClasspath();
        if (javaBin == null || classpath == null)
        {
            return new JavaDocumentResult(false, 0, new(), "Java runtime or PdfBoxWorker JAR/class not found.");
        }

        try
        {
            var psi = new ProcessStartInfo(javaBin)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-Djava.awt.headless=true");
            psi.ArgumentList.Add("-cp");
            psi.ArgumentList.Add(classpath);
            psi.ArgumentList.Add("PdfBoxWorker");
            psi.ArgumentList.Add(pdfFilePath);

            if (oneBasedPageNumbers is { Count: > 0 })
            {
                psi.ArgumentList.Add("--pages");
                psi.ArgumentList.Add(string.Join(",", oneBasedPageNumbers.Distinct()));
            }

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return new JavaDocumentResult(false, 0, new(), "Failed to start Java PDFBox worker.");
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
                _logger.LogDebug("Java PDFBox worker exited {Code}: {Err}", proc.ExitCode, stderr);
                return new JavaDocumentResult(false, 0, new(), string.IsNullOrWhiteSpace(stderr) ? "Empty output." : stderr.Trim());
            }

            // PDFBox logs occasional font warnings to stderr; parse stdout JSON cleanly
            int braceIdx = stdout.IndexOf('{');
            if (braceIdx > 0) stdout = stdout[braceIdx..];

            var parsed = JsonSerializer.Deserialize<WorkerPayload>(stdout, JsonOptions);
            if (parsed is not { Ok: true })
            {
                return new JavaDocumentResult(false, 0, new(), parsed?.Error ?? "PDFBox worker error.");
            }

            var map = new Dictionary<int, JavaPageData>();
            if (parsed.Pages != null)
            {
                foreach (var p in parsed.Pages)
                {
                    var words = (p.Words ?? new())
                        .Where(w => !string.IsNullOrWhiteSpace(w.Text))
                        .Select(w => new JavaWordBox(w.Left, w.Right, w.Bottom, w.Top, DotLeaderRegex.Replace(w.Text!, " ").Trim()))
                        .Where(w => !string.IsNullOrWhiteSpace(w.Text))
                        .ToList();

                    var rows = (p.TableRows ?? new())
                        .Select(r => r.Select(c => DotLeaderRegex.Replace(c ?? string.Empty, " ").Trim()).ToList())
                        .Where(r => r.Any(c => !string.IsNullOrWhiteSpace(c)))
                        .ToList();

                    map[p.PageNumber] = new JavaPageData(p.PageNumber, words.Count, p.HasLattice, words, rows);
                }
            }

            return new JavaDocumentResult(true, parsed.ElapsedMs, map);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Java PDFBox extraction skipped");
            return new JavaDocumentResult(false, 0, new(), ex.Message);
        }
    }

    private string? ResolveClasspath()
    {
        if (string.IsNullOrWhiteSpace(_workerDir) || !Directory.Exists(_workerDir)) return null;
        var classFile = Path.Combine(_workerDir, "PdfBoxWorker.class");
        if (!File.Exists(classFile)) return null;

        var jar = Directory.EnumerateFiles(_workerDir, "pdfbox-app-*.jar").OrderByDescending(f => f).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(jar)) return null;

        return $"{_workerDir}{Path.PathSeparator}{jar}";
    }

    private static string? ResolveJavaExecutable()
    {
        string exe = OperatingSystem.IsWindows() ? "java.exe" : "java";
        string[] candidates =
        [
            "/opt/homebrew/opt/openjdk@21/bin/java",
            "/opt/homebrew/opt/openjdk/bin/java",
            "/usr/bin/java"
        ];
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir, exe);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private static string ResolveWorkerDir(string? envRoot)
    {
        if (!string.IsNullOrWhiteSpace(envRoot) && Directory.Exists(Path.Combine(envRoot, "JavaWorker")))
            return Path.Combine(envRoot, "JavaWorker");

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            var direct = Path.Combine(dir.FullName, "JavaWorker");
            if (Directory.Exists(direct)) return direct;

            var nested = Path.Combine(dir.FullName, "PdfSolverMvc", "JavaWorker");
            if (Directory.Exists(nested)) return nested;

            dir = dir.Parent;
        }

        return Path.Combine(envRoot ?? AppContext.BaseDirectory, "JavaWorker");
    }

    private sealed class WorkerPayload
    {
        public bool Ok { get; set; }
        public long ElapsedMs { get; set; }
        public List<PagePayload>? Pages { get; set; }
        public string? Error { get; set; }
    }

    private sealed class PagePayload
    {
        public int PageNumber { get; set; }
        public int WordCount { get; set; }
        public bool HasLattice { get; set; }
        public List<WordPayload>? Words { get; set; }
        public List<List<string>>? TableRows { get; set; }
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
