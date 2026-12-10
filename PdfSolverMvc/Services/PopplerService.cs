using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PdfSolverMvc.Services;

// Wrapper around C++ Poppler CLI (pdftotext -bbox-layout) for independent CMap decoding,
// spatial block/line/word box extraction, dot-leader separation, and column grid construction.
public sealed class PopplerService
{
    public sealed record PopplerWordBox(
        double Left,
        double Right,
        double Bottom,
        double Top,
        int BlockIndex,
        int LineIndex,
        string Text);

    public sealed record PopplerPageData(
        int PageNumber,
        double Width,
        double Height,
        List<PopplerWordBox> Words,
        List<string> Tokens,
        List<List<string>> TableRows);

    public sealed record PopplerDocumentResult(
        bool Available,
        Dictionary<int, PopplerPageData> Pages,
        string? Error = null);

    private static readonly Regex DotLeaderRegex = new(@"^[.\-_·…]{4,}$", RegexOptions.Compiled);
    private static readonly Regex InlineDotLeaderRegex = new(@"\.{4,}", RegexOptions.Compiled);
    private static readonly Regex TokenSplitRegex = new(@"[^\w\.\-\/#°]+", RegexOptions.Compiled);

    private readonly ILogger<PopplerService> _logger;

    public PopplerService(ILogger<PopplerService> logger)
    {
        _logger = logger;
    }

    public PopplerService()
        : this(Microsoft.Extensions.Logging.Abstractions.NullLogger<PopplerService>.Instance)
    {
    }

    public bool IsAvailable => ResolveBinaryPath() != null;
    public string? BinaryPath => ResolveBinaryPath();

    public Task<PopplerDocumentResult> ExtractDocumentAsync(
        string? pdfFilePath,
        int? firstPage = null,
        int? lastPage = null,
        CancellationToken cancellationToken = default)
        => RunBboxLayoutAsync(pdfFilePath, firstPage, lastPage, cancellationToken);

    public async Task<PopplerPageData?> ExtractPageAsync(
        string? pdfFilePath,
        int oneBasedPageNumber,
        CancellationToken cancellationToken = default)
    {
        var res = await RunBboxLayoutAsync(pdfFilePath, oneBasedPageNumber, oneBasedPageNumber, cancellationToken);
        return res.Available && res.Pages.TryGetValue(oneBasedPageNumber, out var pg) ? pg : null;
    }

    private async Task<PopplerDocumentResult> RunBboxLayoutAsync(
        string? pdfFilePath,
        int? firstPage,
        int? lastPage,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
        {
            return new PopplerDocumentResult(false, new(), "PDF file not found.");
        }

        var bin = ResolveBinaryPath();
        if (bin == null)
        {
            return new PopplerDocumentResult(false, new(), "Poppler pdftotext binary not found.");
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

            if (firstPage.HasValue)
            {
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add(firstPage.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (lastPage.HasValue)
            {
                psi.ArgumentList.Add("-l");
                psi.ArgumentList.Add(lastPage.Value.ToString(CultureInfo.InvariantCulture));
            }
            psi.ArgumentList.Add("-bbox-layout");
            psi.ArgumentList.Add(pdfFilePath);
            psi.ArgumentList.Add("-");

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return new PopplerDocumentResult(false, new(), "Failed to start Poppler pdftotext.");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(90));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var xml = await stdoutTask;
            var stderr = await stderrTask;
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(xml))
            {
                _logger.LogDebug("Poppler exited {Code}: {Err}", proc.ExitCode, stderr);
                return new PopplerDocumentResult(false, new(), string.IsNullOrWhiteSpace(stderr) ? "Poppler returned empty output." : stderr.Trim());
            }

            int startPageNum = firstPage ?? 1;
            var pages = ParseBboxXhtml(xml, startPageNum);
            return new PopplerDocumentResult(true, pages);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Poppler extraction skipped");
            return new PopplerDocumentResult(false, new(), ex.Message);
        }
    }

    internal static Dictionary<int, PopplerPageData> ParseBboxXhtml(string xhtml, int startPageNumber = 1)
    {
        var result = new Dictionary<int, PopplerPageData>();
        if (string.IsNullOrWhiteSpace(xhtml)) return result;

        // Strip <!DOCTYPE ...> so XDocument parses swiftly without DTD resolution
        int docTagIdx = xhtml.IndexOf("<doc", StringComparison.OrdinalIgnoreCase);
        string fragment = docTagIdx >= 0 ? xhtml[docTagIdx..] : xhtml;
        int endDocIdx = fragment.LastIndexOf("</doc>", StringComparison.OrdinalIgnoreCase);
        if (endDocIdx >= 0)
        {
            fragment = fragment[..(endDocIdx + 6)];
        }
        else
        {
            return result;
        }

        var doc = XDocument.Parse(fragment);
        int pageOffset = 0;

        foreach (var pageEl in doc.Descendants().Where(e => e.Name.LocalName == "page"))
        {
            int pageNumber = startPageNumber + pageOffset;
            pageOffset++;

            double pageW = ParseDouble(pageEl.Attribute("width")?.Value, 595.0);
            double pageH = ParseDouble(pageEl.Attribute("height")?.Value, 842.0);

            var words = new List<PopplerWordBox>();
            var tokens = new List<string>();
            int blockIdx = 0;
            int lineIdx = 0;

            foreach (var blockEl in pageEl.Descendants().Where(e => e.Name.LocalName == "block"))
            {
                blockIdx++;
                foreach (var lineEl in blockEl.Elements().Where(e => e.Name.LocalName == "line"))
                {
                    lineIdx++;
                    foreach (var wordEl in lineEl.Elements().Where(e => e.Name.LocalName == "word"))
                    {
                        var text = (wordEl.Value ?? string.Empty).Trim();
                        if (string.IsNullOrWhiteSpace(text)) continue;

                        double xMin = ParseDouble(wordEl.Attribute("xMin")?.Value, 0);
                        double yMin = ParseDouble(wordEl.Attribute("yMin")?.Value, 0);
                        double xMax = ParseDouble(wordEl.Attribute("xMax")?.Value, xMin + 4);
                        double yMax = ParseDouble(wordEl.Attribute("yMax")?.Value, yMin + 8);

                        // Split dot-leader glued text like "baseplates......" if present inside a single token
                        var normalizedText = DotLeaderRegex.IsMatch(text)
                            ? string.Empty
                            : InlineDotLeaderRegex.Replace(text, " ").Trim();
                        if (string.IsNullOrEmpty(normalizedText)) continue;

                        double pdfBottom = Math.Max(0, pageH - yMax);
                        double pdfTop = Math.Max(pdfBottom + 1, pageH - yMin);

                        words.Add(new PopplerWordBox(xMin, xMax, pdfBottom, pdfTop, blockIdx, lineIdx, normalizedText));

                        foreach (var tok in TokenSplitRegex.Replace(normalizedText, " ").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        {
                            var t = tok.Trim('.', ',', ';', ':');
                            if (t.Length > 0) tokens.Add(t);
                        }
                    }
                }
            }

            var tableRows = BuildTableRows(words);
            result[pageNumber] = new PopplerPageData(pageNumber, pageW, pageH, words, tokens, tableRows);
        }

        return result;
    }

    internal static List<List<string>> BuildTableRows(IReadOnlyList<PopplerWordBox> words)
    {
        if (words == null || words.Count == 0) return new List<List<string>>();

        // Group words by horizontal line center Y (tolerance ~3.8pt)
        var sorted = words
            .OrderByDescending(w => (w.Bottom + w.Top) / 2.0)
            .ThenBy(w => w.Left)
            .ToList();

        var yRows = new List<List<PopplerWordBox>>();
        double curY = (sorted[0].Bottom + sorted[0].Top) / 2.0;
        var curRow = new List<PopplerWordBox>();

        foreach (var w in sorted)
        {
            double wy = (w.Bottom + w.Top) / 2.0;
            if (Math.Abs(wy - curY) <= 3.8)
            {
                curRow.Add(w);
            }
            else
            {
                yRows.Add(curRow.OrderBy(x => x.Left).ToList());
                curRow = new List<PopplerWordBox> { w };
                curY = wy;
            }
        }
        if (curRow.Count > 0) yRows.Add(curRow.OrderBy(x => x.Left).ToList());

        // Split each line at horizontal gaps >= 12pt into visual segments
        var rawSegments = new List<List<(double StartX, string Text)>>();
        var xStarts = new List<double>();

        foreach (var lineWords in yRows)
        {
            var segs = new List<(double StartX, string Text)>();
            var sb = new StringBuilder();
            double segStart = lineWords[0].Left;
            double prevRight = -1;

            foreach (var w in lineWords)
            {
                if (prevRight >= 0 && (w.Left - prevRight) >= 12.0 && sb.Length > 0)
                {
                    segs.Add((segStart, sb.ToString().Trim()));
                    xStarts.Add(segStart);
                    sb.Clear();
                    segStart = w.Left;
                }
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(w.Text);
                prevRight = w.Right;
            }

            if (sb.Length > 0)
            {
                segs.Add((segStart, sb.ToString().Trim()));
                xStarts.Add(segStart);
            }

            if (segs.Count > 0) rawSegments.Add(segs);
        }

        if (xStarts.Count == 0) return new List<List<string>>();

        // Cluster shared column X-anchors
        xStarts.Sort();
        var colAnchors = new List<double>();
        double sum = xStarts[0];
        int count = 1;
        for (int i = 1; i < xStarts.Count; i++)
        {
            if (xStarts[i] - (sum / count) <= 18.0)
            {
                sum += xStarts[i];
                count++;
            }
            else
            {
                colAnchors.Add(sum / count);
                sum = xStarts[i];
                count = 1;
            }
        }
        colAnchors.Add(sum / count);

        int colCount = Math.Clamp(colAnchors.Count, 1, 24);
        var grid = new List<List<string>>(rawSegments.Count);

        foreach (var lineSegs in rawSegments)
        {
            var cells = Enumerable.Repeat(string.Empty, colCount).ToList();
            foreach (var (sx, text) in lineSegs)
            {
                int bestCol = 0;
                double bestDist = double.MaxValue;
                for (int c = 0; c < colCount; c++)
                {
                    double d = Math.Abs(sx - colAnchors[c]);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestCol = c;
                    }
                }
                cells[bestCol] = string.IsNullOrEmpty(cells[bestCol]) ? text : $"{cells[bestCol]} {text}";
            }
            if (cells.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                grid.Add(cells);
            }
        }

        return grid;
    }

    private static double ParseDouble(string? s, double fallback)
        => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static string? ResolveBinaryPath()
    {
        string[] candidates =
        [
            "/opt/homebrew/bin/pdftotext",
            "/usr/local/bin/pdftotext",
            "/usr/bin/pdftotext"
        ];
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir, OperatingSystem.IsWindows() ? "pdftotext.exe" : "pdftotext");
            if (File.Exists(full)) return full;
        }
        return null;
    }
}
