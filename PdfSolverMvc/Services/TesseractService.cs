using System.Diagnostics;
using System.Globalization;
using System.Text;
using SkiaSharp;

namespace PdfSolverMvc.Services;

// Optional C++ Tesseract 5.x CLI engine used alongside PaddleOCR to cross-vote ambiguous/low-confidence cells (e.g. O vs 0, 1OO% -> 100%).
public sealed class TesseractService
{
    public sealed record TesseractWordBox(
        int Left,
        int Top,
        int Width,
        int Height,
        float Confidence,
        string Text);

    private readonly ILogger<TesseractService> _logger;

    public TesseractService(ILogger<TesseractService> logger)
    {
        _logger = logger;
    }

    public TesseractService()
        : this(Microsoft.Extensions.Logging.Abstractions.NullLogger<TesseractService>.Instance)
    {
    }

    public bool IsAvailable => ResolveBinaryPath() != null;
    public string? BinaryPath => ResolveBinaryPath();

    public async Task<List<TesseractWordBox>> RecognizeWordsAsync(
        SKBitmap bitmap,
        CancellationToken cancellationToken = default,
        int psm = 6)
    {
        var bin = ResolveBinaryPath();
        if (bin == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            return new List<TesseractWordBox>();

        string tmpPng = Path.Combine(Path.GetTempPath(), $"tess_{Guid.NewGuid():N}.png");
        try
        {
            using (var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 95))
            {
                await File.WriteAllBytesAsync(tmpPng, encoded.ToArray(), cancellationToken);
            }

            var psi = new ProcessStartInfo(bin)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add(tmpPng);
            psi.ArgumentList.Add("stdout");
            psi.ArgumentList.Add("-l");
            psi.ArgumentList.Add("eng");
            psi.ArgumentList.Add("--psm");
            psi.ArgumentList.Add(psm.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("tsv");

            using var proc = Process.Start(psi);
            if (proc == null) return new List<TesseractWordBox>();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var tsv = await stdoutTask;
            _ = await stderrTask;
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(tsv))
                return new List<TesseractWordBox>();

            return ParseTsvWords(tsv);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Tesseract cross-check skipped");
            return new List<TesseractWordBox>();
        }
        finally
        {
            try { if (File.Exists(tmpPng)) File.Delete(tmpPng); } catch { }
        }
    }

    internal static List<TesseractWordBox> ParseTsvWords(string tsv)
    {
        var words = new List<TesseractWordBox>();
        if (string.IsNullOrWhiteSpace(tsv)) return words;

        using var reader = new StringReader(tsv);
        string? line;
        bool isHeader = true;
        while ((line = reader.ReadLine()) != null)
        {
            if (isHeader)
            {
                isHeader = false;
                if (line.StartsWith("level\t", StringComparison.OrdinalIgnoreCase)) continue;
            }

            var cols = line.Split('\t');
            if (cols.Length < 12) continue;
            if (!int.TryParse(cols[0], out int level) || level != 5) continue;

            var text = cols[11].Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;

            if (int.TryParse(cols[6], out int l) &&
                int.TryParse(cols[7], out int t) &&
                int.TryParse(cols[8], out int w) &&
                int.TryParse(cols[9], out int h) &&
                float.TryParse(cols[10], NumberStyles.Float, CultureInfo.InvariantCulture, out float conf))
            {
                words.Add(new TesseractWordBox(l, t, w, h, Math.Max(0f, conf / 100f), text));
            }
        }
        return words;
    }

    private static string? ResolveBinaryPath()
    {
        string[] candidates =
        [
            "/opt/homebrew/bin/tesseract",
            "/usr/local/bin/tesseract",
            "/usr/bin/tesseract"
        ];
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir, OperatingSystem.IsWindows() ? "tesseract.exe" : "tesseract");
            if (File.Exists(full)) return full;
        }
        return null;
    }
}
