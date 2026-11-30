using System.Text;
using System.Text.RegularExpressions;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

/// <summary>
/// Dedicated CsvExportService for RFC 4180 compliant CSV exports.
/// Enforces:
/// 1. Punctuation spacing normalization (e.g. ~~19 , 23 , 48 , 55~~ -> ~~19,23,48,55~~).
/// 2. Merging split markdown tags around punctuation (~~3~~.~~0~~ -> ~~3.0~~).
/// 3. Guarding against struck placeholder dashes (strips accidental ~~-~~ to plain -).
/// 4. Strict table boundary isolation (no injected headers into table data unless requested).
/// </summary>
public class CsvExportService
{
    private static readonly Regex StruckSpanRegex = new(@"~~(.*?)~~", RegexOptions.Compiled);

    /// <summary>
    /// Exports extracted PDF pages to clean RFC 4180 CSV format.
    /// </summary>
    public byte[] ExportToCsv(
        List<PdfPageContent> pages,
        bool excludeStruck = false,
        bool includePageHeaders = false)
    {
        var sb = new StringBuilder();
        var cleanPages = pages ?? new List<PdfPageContent>();

        bool isFirstPage = true;
        foreach (var page in cleanPages)
        {
            if (includePageHeaders)
            {
                if (!isFirstPage) sb.AppendLine();
                sb.AppendLine($"\"--- Page {page.PageNumber} ---\"");
            }

            if (page.TableRows != null && page.TableRows.Count > 0)
            {
                foreach (var row in page.TableRows)
                {
                    if (row == null || row.Count == 0) continue;

                    var escapedCells = row.Select(cell => FormatCellForCsv(cell, excludeStruck));
                    sb.AppendLine(string.Join(",", escapedCells));
                }
            }
            else if (!string.IsNullOrWhiteSpace(page.Content))
            {
                var lines = page.Content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines)
                {
                    var cols = line.Split(" | ", StringSplitOptions.None);
                    var escapedCells = cols.Select(col => FormatCellForCsv(col, excludeStruck));
                    sb.AppendLine(string.Join(",", escapedCells));
                }
            }

            isFirstPage = false;
        }

        return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    }

    /// <summary>
    /// Formats a single cell value for CSV output:
    /// Normalizes punctuation spacing, cleans up dashes, applies excludeStruck if requested,
    /// and escapes quotes per RFC 4180.
    /// </summary>
    public static string FormatCellForCsv(string? cell, bool excludeStruck)
    {
        var text = cell ?? string.Empty;

        // Apply strikethrough & punctuation normalization
        text = PdfPigStrikethroughService.NormalizeCellText(text);

        if (excludeStruck)
        {
            text = StruckSpanRegex.Replace(text, string.Empty).Trim();
        }

        // RFC 4180 escape: wrap in quotes and escape internal quotes
        return $"\"{text.Replace("\"", "\"\"")}\"";
    }
}
