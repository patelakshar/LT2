using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;

namespace PdfSolverMvc.Services;

/// <summary>
/// Wraps the external Java tabula-java v1.0.5 worker (TabulaWorker) for same-page
/// Nurminen lattice &amp; stream table detection alongside PdfPig, PDFBox, Poppler, and Rust.
/// Uses its own isolated JavaWorker/Tabula classpath (PDFBox 2.0.24) so it never collides with PDFBox 3.0.4.
/// </summary>
public class TabulaJavaService
{
    public sealed record TabulaPageData(
        int PageNumber,
        string Method,
        bool HasLattice,
        int TableCount,
        List<List<string>> TableRows);

    public sealed record TabulaDocumentResult(
        bool Available,
        long ElapsedMs,
        Dictionary<int, TabulaPageData> Pages,
        string? Error = null);

    private static readonly Regex DotLeaderRegex = new(@"\.{3,}", RegexOptions.Compiled);
    private readonly ILogger<TabulaJavaService> _logger;
    private readonly string? _javaExe;
    private readonly string _workerDir;

    public TabulaJavaService(ILogger<TabulaJavaService>? logger = null, IWebHostEnvironment? env = null)
    {
        _logger = logger ?? NullLogger<TabulaJavaService>.Instance;
        _javaExe = ResolveJavaExecutable();
        _workerDir = ResolveWorkerDir(env?.ContentRootPath);
    }

    public bool IsAvailable => _javaExe != null && ResolveClasspath() != null;

    public async Task<TabulaDocumentResult> ExtractPagesAsync(
        string pdfFilePath,
        IReadOnlyCollection<int>? pages = null,
        CancellationToken cancellationToken = default)
    {
        var cp = ResolveClasspath();
        if (_javaExe == null || cp == null || !File.Exists(pdfFilePath))
        {
            return new TabulaDocumentResult(false, 0, new(), "Tabula Java worker unavailable.");
        }

        try
        {
            var psi = new ProcessStartInfo(_javaExe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = _workerDir
            };
            psi.ArgumentList.Add("-Xmx512m");
            psi.ArgumentList.Add("-Djava.awt.headless=true");
            psi.ArgumentList.Add("-Dorg.slf4j.simpleLogger.defaultLogLevel=off");
            psi.ArgumentList.Add("-cp");
            psi.ArgumentList.Add(cp);
            psi.ArgumentList.Add("TabulaWorker");
            psi.ArgumentList.Add(pdfFilePath);

            if (pages is { Count: > 0 })
            {
                psi.ArgumentList.Add("--pages");
                psi.ArgumentList.Add(string.Join(",", pages.Distinct().OrderBy(x => x)));
            }

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return new TabulaDocumentResult(false, 0, new(), "Failed to start Tabula Java worker.");
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(75));
            await proc.WaitForExitAsync(timeoutCts.Token);

            var stdout = await stdoutTask;
            _ = await stderrTask;
            if (string.IsNullOrWhiteSpace(stdout))
            {
                return new TabulaDocumentResult(false, 0, new(), "Empty output from Tabula worker.");
            }

            var parsed = JsonSerializer.Deserialize<WorkerPayload>(stdout, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            if (parsed is not { Available: true })
            {
                return new TabulaDocumentResult(false, 0, new(), parsed?.Error ?? "Tabula worker returned error.");
            }

            var map = new Dictionary<int, TabulaPageData>();
            if (parsed.Pages != null)
            {
                foreach (var kv in parsed.Pages)
                {
                    if (!int.TryParse(kv.Key, out int pNum)) pNum = kv.Value.PageNumber;
                    var rows = (kv.Value.TableRows ?? new())
                        .Select(r => r.Select(c => DotLeaderRegex.Replace(c ?? string.Empty, " ").Trim()).ToList())
                        .Where(r => r.Any(c => !string.IsNullOrWhiteSpace(c)))
                        .ToList();

                    map[pNum] = new TabulaPageData(
                        pNum,
                        kv.Value.Method ?? "tabula-stream",
                        kv.Value.HasLattice,
                        kv.Value.TableCount,
                        rows);
                }
            }

            return new TabulaDocumentResult(true, parsed.ElapsedMs, map);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Tabula Java extraction skipped");
            return new TabulaDocumentResult(false, 0, new(), ex.Message);
        }
    }

    private string? ResolveClasspath()
    {
        if (string.IsNullOrWhiteSpace(_workerDir) || !Directory.Exists(_workerDir)) return null;
        var classFile = Path.Combine(_workerDir, "TabulaWorker.class");
        var libDir = Path.Combine(_workerDir, "lib");
        if (!File.Exists(classFile) || !Directory.Exists(libDir)) return null;

        var jars = Directory.EnumerateFiles(libDir, "*.jar").OrderBy(f => f).ToList();
        if (!jars.Any(j => Path.GetFileName(j).StartsWith("tabula-", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return _workerDir + Path.PathSeparator + string.Join(Path.PathSeparator, jars);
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
        if (!string.IsNullOrWhiteSpace(envRoot))
        {
            var p = Path.Combine(envRoot, "JavaWorker", "Tabula");
            if (Directory.Exists(p)) return p;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            var direct = Path.Combine(dir.FullName, "JavaWorker", "Tabula");
            if (Directory.Exists(direct)) return direct;
            var sub = Path.Combine(dir.FullName, "PdfSolverMvc", "JavaWorker", "Tabula");
            if (Directory.Exists(sub)) return sub;
            dir = dir.Parent;
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "JavaWorker", "Tabula");
    }

    private sealed class WorkerPayload
    {
        [JsonPropertyName("available")] public bool Available { get; set; }
        [JsonPropertyName("pageCount")] public int PageCount { get; set; }
        [JsonPropertyName("elapsedMs")] public long ElapsedMs { get; set; }
        [JsonPropertyName("pages")] public Dictionary<string, PagePayload>? Pages { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    private sealed class PagePayload
    {
        [JsonPropertyName("pageNumber")] public int PageNumber { get; set; }
        [JsonPropertyName("method")] public string? Method { get; set; }
        [JsonPropertyName("hasLattice")] public bool HasLattice { get; set; }
        [JsonPropertyName("tableCount")] public int TableCount { get; set; }
        [JsonPropertyName("tableRows")] public List<List<string>>? TableRows { get; set; }
    }
}
