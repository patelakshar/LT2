using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PdfSolverMvc.Services;

// Independent deterministic C++ Poppler (`pdftotext`) cross-verification engine.
// Audits extracted table word coverage without any AI/LLM calls.
public class PopplerAuditService
{
    public sealed record PopplerPageAudit(
        bool Available,
        int PopplerTokenCount,
        int MatchedTokenCount,
        double CoveragePercent,
        List<string> MissingSampleTokens);

    private static readonly Lazy<string?> PdfToTextBinary = new(() =>
    {
        string[] candidates =
        [
            "/opt/homebrew/bin/pdftotext",
            "/usr/local/bin/pdftotext",
            "/usr/bin/pdftotext"
        ];
        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }
        return null;
    });

    private static readonly Regex TokenSplitRegex = new(@"[^\w\.\-\/#°]+", RegexOptions.Compiled);

    public bool IsAvailable => PdfToTextBinary.Value != null;

    public PopplerPageAudit VerifyPage(string? pdfFilePath, int oneBasedPageNumber, IEnumerable<List<string>> extractedRows)
    {
        var bin = PdfToTextBinary.Value;
        if (bin == null || string.IsNullOrWhiteSpace(pdfFilePath) || !File.Exists(pdfFilePath))
        {
            return new PopplerPageAudit(false, 0, 0, 100.0, new List<string>());
        }

        try
        {
            var psi = new ProcessStartInfo(bin)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(oneBasedPageNumber.ToString());
            psi.ArgumentList.Add("-l");
            psi.ArgumentList.Add(oneBasedPageNumber.ToString());
            psi.ArgumentList.Add("-raw");
            psi.ArgumentList.Add(pdfFilePath);
            psi.ArgumentList.Add("-");

            using var proc = Process.Start(psi);
            if (proc == null) return new PopplerPageAudit(false, 0, 0, 100.0, new List<string>());

            var popplerText = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(3500))
            {
                try { proc.Kill(true); } catch { }
                return new PopplerPageAudit(false, 0, 0, 100.0, new List<string>());
            }
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(popplerText))
            {
                return new PopplerPageAudit(false, 0, 0, 100.0, new List<string>());
            }

            var popTokens = TokenizeNormalized(popplerText);
            if (popTokens.Count == 0)
            {
                return new PopplerPageAudit(true, 0, 0, 100.0, new List<string>());
            }

            var rowText = string.Join(" ", extractedRows.SelectMany(r => r).Select(c => c ?? string.Empty));
            // Normalize spacing artifacts that our extractor legitimately repairs (- 300# vs -300#, Temperature °C vs Temperature°C, ’’ vs ")
            var compactOur = Regex.Replace(
                rowText.Replace("~~", "").Replace("’’", "\"").Replace(" ", ""),
                @"[^\w\.\-\/#°""]+",
                "");
            var ourTokens = TokenizeNormalized(rowText);

            var missing = new List<string>();
            int matched = 0;
            foreach (var tok in popTokens)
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

            double pct = Math.Round((matched / (double)popTokens.Count) * 100.0, 1);
            return new PopplerPageAudit(true, popTokens.Count, matched, pct, missing.Take(10).ToList());
        }
        catch
        {
            return new PopplerPageAudit(false, 0, 0, 100.0, new List<string>());
        }
    }

    private static HashSet<string> TokenizeNormalized(string text)
    {
        var clean = TokenSplitRegex.Replace(text.Replace("~~", " ").Replace("’’", "\""), " ");
        return clean.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('.', ',', ';', ':'))
            .Where(t => t.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
