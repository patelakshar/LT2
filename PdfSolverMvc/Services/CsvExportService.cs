using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

// Builds normalized table rows and RFC 4180 CSV exports for both UI preview and download.
public class CsvExportService
{
    private static readonly Regex StruckSpanRegex = new(@"~~(.*?)~~", RegexOptions.Compiled);
    private static readonly Regex AlphanumericRegex = new(@"[A-Za-z0-9]", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    public static List<List<string>> BuildNormalizedCsvRows(PdfPageContent page)
    {
        return BuildNormalizedCsvRows(page, includeImageColumns: false, out _);
    }

    public static List<List<string>> BuildNormalizedCsvRows(PdfPageContent page, bool includeImageColumns, out int[] columnMap)
    {
        columnMap = Array.Empty<int>();
        if (page == null) return new List<List<string>>();

        List<List<string>> rows;
        if (page.TableRows != null && page.TableRows.Count > 0)
        {
            rows = page.TableRows
                .Where(r => r != null)
                .Select(r => r.Select(c => c ?? string.Empty).ToList())
                .ToList();
        }
        else if (!string.IsNullOrWhiteSpace(page.Content))
        {
            rows = page.Content
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(" | ", StringSplitOptions.None).Select(c => c.Trim()).ToList())
                .Where(r => r.Any(c => !string.IsNullOrWhiteSpace(c)))
                .ToList();
        }
        else
        {
            return new List<List<string>>();
        }

        if (rows.Count == 0) return rows;

        int maxCols = rows.Max(r => r.Count);
        foreach (var r in rows)
        {
            while (r.Count < maxCols) r.Add(string.Empty);
        }

        // 1. Apply explicit StruckCellsMask if present
        if (!string.IsNullOrWhiteSpace(page.StruckCellsMask))
        {
            try
            {
                var mask = JsonSerializer.Deserialize<bool[][]>(page.StruckCellsMask);
                if (mask != null)
                {
                    for (int r = 0; r < Math.Min(rows.Count, mask.Length); r++)
                    {
                        var mRow = mask[r];
                        if (mRow == null) continue;
                        for (int c = 0; c < Math.Min(rows[r].Count, mRow.Length); c++)
                        {
                            if (mRow[c] && AlphanumericRegex.IsMatch(rows[r][c]) && !rows[r][c].Contains("~~"))
                            {
                                rows[r][c] = $"~~{rows[r][c].Trim()}~~";
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore malformed mask JSON
            }
        }

        // 2. Sync struck spans/cells from matching lines in page.Content into corresponding CSV cells (row-scoped)
        if (!string.IsNullOrWhiteSpace(page.Content) && page.Content.Contains("~~"))
        {
            var struckLines = new List<(string LinePlainNorm, HashSet<string> StruckTokens)>();

            var contentLines = page.Content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawLine in contentLines)
            {
                if (!rawLine.Contains("~~")) continue;

                var lineStruckTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match m in StruckSpanRegex.Matches(rawLine))
                {
                    var normSpan = NormalizeForMatch(m.Groups[1].Value);
                    if (normSpan.Length >= 2 && AlphanumericRegex.IsMatch(normSpan))
                    {
                        lineStruckTokens.Add(normSpan);
                    }
                }

                var pipeParts = rawLine.Split(" | ", StringSplitOptions.None);
                foreach (var part in pipeParts)
                {
                    if (part.Contains("~~"))
                    {
                        var normPart = NormalizeForMatch(part.Replace("~~", ""));
                        if (normPart.Length >= 2 && AlphanumericRegex.IsMatch(normPart))
                        {
                            lineStruckTokens.Add(normPart);
                        }
                    }
                }

                var lineNorm = NormalizeForMatch(rawLine.Replace("~~", "").Replace(" | ", " "));
                if (!string.IsNullOrEmpty(lineNorm) && lineStruckTokens.Count > 0)
                {
                    struckLines.Add((lineNorm, lineStruckTokens));
                }
            }

            if (struckLines.Count > 0)
            {
                for (int r = 1; r < rows.Count; r++)
                {
                    var row = rows[r];
                    var rowPlainNorm = NormalizeForMatch(string.Join(" ", row.Where(c => !string.IsNullOrWhiteSpace(c))).Replace("~~", ""));
                    if (string.IsNullOrEmpty(rowPlainNorm)) continue;

                    var matchedLine = struckLines.FirstOrDefault(sl =>
                        sl.LinePlainNorm.Equals(rowPlainNorm, StringComparison.OrdinalIgnoreCase));

                    if (matchedLine.StruckTokens == null) continue;

                    for (int c = 0; c < row.Count; c++)
                    {
                        var cell = row[c];
                        if (string.IsNullOrWhiteSpace(cell) || !AlphanumericRegex.IsMatch(cell) || cell.Contains("~~"))
                        {
                            continue;
                        }

                        var normCell = NormalizeForMatch(cell);
                        if (matchedLine.StruckTokens.Contains(normCell))
                        {
                            row[c] = $"~~{cell.Trim()}~~";
                        }
                    }
                }
            }
        }

        // 3. Enforce row-level consistency (e.g. MESC + DNs struck or Remarks == Deleted -> strike Item description)
        PdfPigStrikethroughService.ApplyRowLevelConsistency(rows);

        // 4. Normalize cell text and enforce standalone dash guard
        for (int r = 0; r < rows.Count; r++)
        {
            for (int c = 0; c < rows[r].Count; c++)
            {
                rows[r][c] = PdfPigStrikethroughService.NormalizeCellText(rows[r][c]);
            }
        }

        var keepImageCols = includeImageColumns && page.Images != null
            ? page.Images.Where(i => i.IsMeaningfulPhoto && i.TargetColIndex.HasValue).Select(i => i.TargetColIndex!.Value).ToHashSet()
            : null;
        return TrimEmptySpacerColumns(rows, keepImageCols, out columnMap);
    }

    private static string NormalizeForMatch(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return WhitespaceRegex.Replace(text.Trim(), " ");
    }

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
            var rows = BuildNormalizedCsvRows(page);
            if (rows.Count == 0) continue;

            if (includePageHeaders)
            {
                if (!isFirstPage) sb.AppendLine();
                sb.AppendLine($"\"--- Page {page.PageNumber} ---\"");
            }

            foreach (var row in rows)
            {
                if (row == null || row.Count == 0) continue;

                var escapedCells = row.Select(cell => FormatCellForCsv(cell, excludeStruck));
                sb.AppendLine(string.Join(",", escapedCells));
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

    private static List<List<string>> TrimEmptySpacerColumns(List<List<string>> rows, HashSet<int>? keepColumns, out int[] columnMap)
    {
        if (rows.Count == 0)
        {
            columnMap = Array.Empty<int>();
            return rows;
        }
        int maxCols = rows.Max(r => r?.Count ?? 0);
        if (maxCols <= 1)
        {
            columnMap = maxCols == 1 ? new[] { 0 } : Array.Empty<int>();
            return rows;
        }

        var activeCols = new List<int>(maxCols);
        for (int c = 0; c < maxCols; c++)
        {
            bool hasContent = rows.Any(r => r != null && c < r.Count && !string.IsNullOrWhiteSpace(r[c])) ||
                              (keepColumns != null && keepColumns.Contains(c));
            if (hasContent) activeCols.Add(c);
        }

        if (activeCols.Count == maxCols || activeCols.Count == 0)
        {
            columnMap = Enumerable.Range(0, maxCols).ToArray();
            return rows;
        }

        columnMap = activeCols.ToArray();
        return rows
            .Select(r => activeCols.Select(c => (r != null && c < r.Count) ? r[c] : string.Empty).ToList())
            .ToList();
    }
}
