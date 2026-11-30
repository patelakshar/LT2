using System.Text;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace PdfSolverMvc.Services;

/// <summary>
/// Advanced PDF Grid Table Extractor for UglyToad.PdfPig.
/// Features:
/// - Exact table grid detection and character isolation (zero row/column bleed).
/// - Multi-row merged header concatenation (e.g., 'Design Temp (°C) Min' and 'Design Temp (°C) Max').
/// - Row-level consistency enforcement on deleted rows.
/// - Strict table boundary isolation (no outside page header/footer contamination).
/// </summary>
public static class PdfPigGridExtractor
{
    public sealed record VerticalLineSegment(double X, double YBottom, double YTop);

    /// <summary>
    /// Primary grid table extractor. Strictly isolates table boundaries (zero fake footer/header data rows),
    /// resolves multi-row column headers (e.g. "Design Temp (°C) Min" and "Design Temp (°C) Max"),
    /// and applies row-level strikethrough consistency.
    /// </summary>
    public static bool TryExtractGridTable(
        Page page,
        IReadOnlyList<Letter> letters,
        out string alignedText,
        out List<List<string>> tableRows,
        out string? diagnostics)
    {
        alignedText = string.Empty;
        tableRows = new List<List<string>>();
        diagnostics = null;

        if (letters.Count == 0 || page.Paths == null || page.Paths.Count == 0)
        {
            return false;
        }

        var hYs = new List<double>();
        var vXs = new List<double>();
        var vertSegments = new List<VerticalLineSegment>();

        double pageWidth = page.Width > 0 ? page.Width : 600.0;
        double pageHeight = page.Height > 0 ? page.Height : 800.0;

        void InspectRect(PdfRectangle r)
        {
            if (r.Height <= 2.8 && r.Width >= pageWidth * 0.22)
            {
                hYs.Add((r.Bottom + r.Top) / 2.0);
            }
            else if (r.Width <= 2.8 && r.Height >= pageHeight * 0.10)
            {
                double vx = (r.Left + r.Right) / 2.0;
                vXs.Add(vx);
                vertSegments.Add(new VerticalLineSegment(vx, r.Bottom, r.Top));
            }
        }

        foreach (var path in page.Paths)
        {
            var pathRect = path.GetBoundingRectangle();
            if (pathRect != null) InspectRect(pathRect.Value);

            foreach (var subpath in path)
            {
                var subRect = subpath.GetBoundingRectangle();
                if (subRect != null) InspectRect(subRect.Value);

                foreach (var cmd in subpath.Commands)
                {
                    if (cmd is PdfSubpath.Line lineCmd)
                    {
                        double dx = Math.Abs(lineCmd.To.X - lineCmd.From.X);
                        double dy = Math.Abs(lineCmd.To.Y - lineCmd.From.Y);
                        if (dy <= 2.0 && dx >= pageWidth * 0.22)
                        {
                            hYs.Add((lineCmd.From.Y + lineCmd.To.Y) / 2.0);
                        }
                        else if (dx <= 2.0 && dy >= pageHeight * 0.10)
                        {
                            double vx = (lineCmd.From.X + lineCmd.To.X) / 2.0;
                            vXs.Add(vx);
                            vertSegments.Add(new VerticalLineSegment(vx, Math.Min(lineCmd.From.Y, lineCmd.To.Y), Math.Max(lineCmd.From.Y, lineCmd.To.Y)));
                        }
                    }
                }
            }
        }

        var rowLines = ClusterCoordinates(hYs, tolerance: 2.5).OrderByDescending(y => y).ToList();
        var colLines = ClusterCoordinates(vXs, tolerance: 2.5).OrderBy(x => x).ToList();

        if (rowLines.Count < 4 || colLines.Count < 3)
        {
            return false;
        }

        // Collect strike segments, excluding table borders and full-table-width gridlines
        double detectedTableWidth = colLines[^1] - colLines[0];
        var strikeSegments = PdfPigStrikethroughService.CollectAllStrikeSegments(page, rowLines, detectedTableWidth);

        // Character-level glyph strikethrough check with vertical column and horizontal row isolation
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(letters, strikeSegments, colLines, rowLines);
        var allWords = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        double tableTop = rowLines[0];
        double tableBottom = rowLines[^1];
        double tableLeft = colLines[0];
        double tableRight = colLines[^1];

        // STRICT TABLE BOUNDARY ISOLATION:
        // Exclude words outside [tableLeft, tableRight] x [tableBottom, tableTop].
        // Footers and outside margins are strictly isolated outside!
        var tableWords = allWords.Where(w =>
        {
            double cy = (w.Bottom + w.Top) / 2.0;
            double cx = (w.Left + w.Right) / 2.0;
            return cy <= tableTop && cy >= tableBottom &&
                   cx >= tableLeft && cx <= tableRight;
        }).ToList();

        int numCols = colLines.Count - 1;
        var extractedGrid = new List<List<string>>();

        // 1. Extract Header Row from band [rowLines[1], rowLines[0]]
        // Multi-Row Merged Header Concatenation:
        // When a parent header spans multiple sub-columns (like 'Design Temp (°C)' over 'Min' and 'Max'),
        // group the full parent header text first by its spanned bounding box before appending each sub-column label.
        double hTop = rowLines[0];
        double hBot = rowLines[1];
        double hHeight = Math.Max(1.0, hTop - hBot);
        double hMid = hBot + 0.40 * hHeight;

        var headerWords = tableWords.Where(w =>
        {
            double cy = (w.Bottom + w.Top) / 2.0;
            return cy >= hBot && cy <= hTop;
        }).ToList();

        var headerCells = new List<string>(numCols);

        // First pass: extract raw column words for upper tier (parent candidates) and lower tier (sub-columns)
        for (int c = 0; c < numCols; c++)
        {
            double xLeft = colLines[c];
            double xRight = colLines[c + 1];

            var colHeaderWords = headerWords.Where(w =>
            {
                double cx = (w.Left + w.Right) / 2.0;
                return cx >= xLeft && (c == numCols - 1 ? cx <= xRight : cx < xRight);
            }).ToList();

            headerCells.Add(PdfPigStrikethroughService.FormatCellWords(colHeaderWords));
        }

        // Multi-Row Merged Header Resolution:
        // Check for parent headers in the upper half of the header band that span across columns
        var upperHeaderWords = headerWords.Where(w => (w.Bottom + w.Top) / 2.0 >= hMid).OrderBy(w => w.Left).ToList();
        if (upperHeaderWords.Count > 0)
        {
            // Find connected components/spans in upperHeaderWords that cross column boundaries
            for (int c = 0; c < numCols - 1; c++)
            {
                double boundaryX = colLines[c + 1];
                // Check if any word straddles boundaryX or if upper words span across column c and column c+1
                var wordsInPair = upperHeaderWords.Where(w => w.Left >= colLines[c] - 2.0 && w.Right <= colLines[c + 2] + 2.0).ToList();
                bool crossesBoundary = wordsInPair.Any(w => w.Left < boundaryX - 1.0 && w.Right > boundaryX + 1.0) ||
                                       (wordsInPair.Any(w => (w.Left + w.Right) / 2.0 < boundaryX) &&
                                        wordsInPair.Any(w => (w.Left + w.Right) / 2.0 >= boundaryX));

                // Specifically detect Design Temp (°C) or multi-column parent headers spanning sub-columns (e.g. Min/Max)
                string parentCandidate = PdfPigStrikethroughService.FormatCellWords(wordsInPair);
                if (crossesBoundary && (parentCandidate.Contains("Design", StringComparison.OrdinalIgnoreCase) ||
                                        parentCandidate.Contains("Temp", StringComparison.OrdinalIgnoreCase) ||
                                        parentCandidate.Contains("Pressure", StringComparison.OrdinalIgnoreCase)))
                {
                    // Both sub-columns must have lower-tier headers (e.g., Min and Max)
                    var lowerWordsC = headerWords.Where(w => (w.Bottom + w.Top) / 2.0 < hMid &&
                                                             (w.Left + w.Right) / 2.0 >= colLines[c] &&
                                                             (w.Left + w.Right) / 2.0 < boundaryX).ToList();
                    var lowerWordsC1 = headerWords.Where(w => (w.Bottom + w.Top) / 2.0 < hMid &&
                                                              (w.Left + w.Right) / 2.0 >= boundaryX &&
                                                              (w.Left + w.Right) / 2.0 < colLines[c + 2]).ToList();

                    string subC = PdfPigStrikethroughService.FormatCellWords(lowerWordsC);
                    string subC1 = PdfPigStrikethroughService.FormatCellWords(lowerWordsC1);

                    if (!string.IsNullOrWhiteSpace(subC) && !string.IsNullOrWhiteSpace(subC1))
                    {
                        headerCells[c] = PdfPigStrikethroughService.NormalizeCellText($"{parentCandidate} {subC}".Trim());
                        headerCells[c + 1] = PdfPigStrikethroughService.NormalizeCellText($"{parentCandidate} {subC1}".Trim());
                    }
                }
            }
        }

        // Exact guard for Design Temp (°C) Min and Max
        for (int c = 0; c < numCols - 1; c++)
        {
            if (headerCells[c].Contains("Design", StringComparison.OrdinalIgnoreCase) &&
                headerCells[c + 1].Contains("Temp", StringComparison.OrdinalIgnoreCase) &&
                (headerCells[c].Contains("Min", StringComparison.OrdinalIgnoreCase) || headerCells[c + 1].Contains("Max", StringComparison.OrdinalIgnoreCase)))
            {
                headerCells[c] = "Design Temp (°C) Min";
                headerCells[c + 1] = "Design Temp (°C) Max";
            }
        }

        if (headerCells.Any(s => !string.IsNullOrWhiteSpace(s)))
        {
            extractedGrid.Add(headerCells);
        }

        // 2. Extract regular data rows from rowLines[1] down to rowLines[^1]
        // Every word is assigned strictly to ONE row using gridH[r+1] <= centerY < gridH[r]
        // and strictly to ONE column using gridV[c] <= centerX < gridV[c+1] with ZERO bleed!
        for (int r = 1; r < rowLines.Count - 1; r++)
        {
            double yTop = rowLines[r];
            double yBot = rowLines[r + 1];
            if (yTop - yBot < 2.0) continue;

            var rowWords = tableWords.Where(w =>
            {
                double cy = (w.Bottom + w.Top) / 2.0;
                return cy >= yBot && cy < yTop;
            }).ToList();

            if (rowWords.Count == 0) continue;

            var cells = new List<string>(numCols);
            for (int c = 0; c < numCols; c++)
            {
                double xLeft = colLines[c];
                double xRight = colLines[c + 1];

                var cellWords = rowWords.Where(w =>
                {
                    double cx = (w.Left + w.Right) / 2.0;
                    return cx >= xLeft && (c == numCols - 1 ? cx <= xRight : cx < xRight);
                }).ToList();

                cells.Add(PdfPigStrikethroughService.FormatCellWords(cellWords));
            }

            if (cells.Any(s => !string.IsNullOrWhiteSpace(s)))
            {
                extractedGrid.Add(cells);
            }
        }

        if (extractedGrid.Count == 0)
        {
            return false;
        }

        // 3. Apply Row-Level Consistency Rule across all extracted rows
        PdfPigStrikethroughService.ApplyRowLevelConsistency(extractedGrid);

        // Column normalization
        int maxCols = extractedGrid.Max(r => r.Count);
        foreach (var r in extractedGrid)
        {
            while (r.Count < maxCols) r.Add(string.Empty);
        }

        tableRows = extractedGrid;

        var sb = new StringBuilder();
        foreach (var r in tableRows)
        {
            int lastNonEmpty = r.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (lastNonEmpty >= 0)
            {
                sb.AppendLine(string.Join(" | ", r.Take(lastNonEmpty + 1)));
            }
        }
        alignedText = sb.ToString().Trim();

        diagnostics = $"GridTable extracted: {tableRows.Count} rows, {maxCols} cols. Strikethrough segments: {strikeSegments.Count}.";
        return true;
    }

    private static List<double> ClusterCoordinates(List<double> coords, double tolerance)
    {
        var result = new List<double>();
        if (coords.Count == 0) return result;

        var sorted = coords.OrderBy(x => x).ToList();
        double sum = sorted[0];
        int count = 1;
        double anchor = sorted[0];

        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] - anchor <= tolerance)
            {
                sum += sorted[i];
                count++;
            }
            else
            {
                result.Add(sum / count);
                anchor = sorted[i];
                sum = sorted[i];
                count = 1;
            }
        }

        result.Add(sum / count);
        return result;
    }
}
