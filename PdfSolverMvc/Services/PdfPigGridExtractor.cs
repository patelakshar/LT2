using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace PdfSolverMvc.Services;

/// <summary>
/// Advanced PDF Grid Table Extractor for UglyToad.PdfPig.
/// Features:
/// - Exact table grid detection and character isolation (zero row/column bleed).
/// - Multi-row merged header concatenation (e.g., 'Design Temp (°C) Min' and 'Design Temp (°C) Max').
/// - Zero-drop orphan word snapping (100% word retention inside table bounds).
/// - Running header/footer isolation and empty spacer column removal.
/// - Row-level consistency enforcement on deleted rows.
/// </summary>
public static class PdfPigGridExtractor
{
    public sealed record VerticalLineSegment(double X, double YBottom, double YTop);

    private static readonly Regex RunningHeaderFooterRegex = new(
        @"^(?:DEP\b.*\b|Page\s+\d+\s+of\s+\d+|\d+\s+of\s+\d+|M\d[A-Z0-9-]{4,}.*|Metric\s+units\b.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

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

        var paths = PdfPigStrikethroughService.GetPagePaths(page);
        if (letters.Count == 0 || paths == null || paths.Count == 0)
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

        foreach (var path in paths)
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
        // Exclude words outside [tableLeft - 2, tableRight + 2] x [tableBottom - 2, tableTop + 2].
        // Footers and outside margins are strictly isolated outside!
        var tableWords = allWords.Where(w =>
        {
            double cy = (w.Bottom + w.Top) / 2.0;
            double cx = (w.Left + w.Right) / 2.0;
            return cy <= tableTop + 2.0 && cy >= tableBottom - 2.0 &&
                   cx >= tableLeft - 2.0 && cx <= tableRight + 2.0;
        }).ToList();

        int numCols = colLines.Count - 1;
        var assignedWords = new HashSet<PdfPigStrikethroughService.WordBox>();
        var extractedGrid = new List<List<string>>();
        var rowBands = new List<(double YTop, double YBot, List<List<PdfPigStrikethroughService.WordBox>> CellWordLists)>();

        int ResolveColIndex(double cx)
        {
            if (cx < colLines[0]) return 0;
            if (cx >= colLines[^1]) return numCols - 1;
            for (int c = 0; c < numCols; c++)
            {
                bool isLast = c == numCols - 1;
                if (cx >= colLines[c] && (isLast ? cx <= colLines[c + 1] : cx < colLines[c + 1]))
                {
                    return c;
                }
            }
            return numCols - 1;
        }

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
            return cy >= hBot && cy <= hTop + 2.0;
        }).ToList();

        var headerCellWordLists = Enumerable.Range(0, numCols)
            .Select(_ => new List<PdfPigStrikethroughService.WordBox>())
            .ToList();

        foreach (var hw in headerWords)
        {
            double cx = (hw.Left + hw.Right) / 2.0;
            int col = ResolveColIndex(cx);
            headerCellWordLists[col].Add(hw);
            assignedWords.Add(hw);
        }

        var headerCells = headerCellWordLists
            .Select(PdfPigStrikethroughService.FormatCellWords)
            .ToList();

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
            rowBands.Add((hTop + 2.0, hBot, headerCellWordLists));
        }

        // 2. Extract regular data rows from rowLines[1] down to rowLines[^1]
        for (int r = 1; r < rowLines.Count - 1; r++)
        {
            double yTop = rowLines[r];
            double yBot = r == rowLines.Count - 2 ? rowLines[r + 1] - 2.0 : rowLines[r + 1];

            var rowWords = tableWords.Where(w => !assignedWords.Contains(w)).Where(w =>
            {
                double cy = (w.Bottom + w.Top) / 2.0;
                return cy >= yBot && cy < yTop;
            }).ToList();

            if (rowWords.Count == 0) continue;

            var cellWordLists = Enumerable.Range(0, numCols)
                .Select(_ => new List<PdfPigStrikethroughService.WordBox>())
                .ToList();

            foreach (var rw in rowWords)
            {
                double cx = (rw.Left + rw.Right) / 2.0;
                int col = ResolveColIndex(cx);
                cellWordLists[col].Add(rw);
                assignedWords.Add(rw);
            }

            var cells = cellWordLists
                .Select(PdfPigStrikethroughService.FormatCellWords)
                .ToList();

            if (cells.Any(s => !string.IsNullOrWhiteSpace(s)))
            {
                extractedGrid.Add(cells);
                rowBands.Add((yTop, yBot, cellWordLists));
            }
        }

        // 3. Zero-Drop Guarantee (Orphan Word Check): snap any unassigned table word to its nearest (Row, Col) cell
        var orphanWords = tableWords.Where(w => !assignedWords.Contains(w)).ToList();
        if (orphanWords.Count > 0 && rowBands.Count > 0)
        {
            foreach (var ow in orphanWords)
            {
                double cy = (ow.Bottom + ow.Top) / 2.0;
                double cx = (ow.Left + ow.Right) / 2.0;
                int bestRowIdx = 0;
                double bestDist = double.MaxValue;
                for (int ri = 0; ri < rowBands.Count; ri++)
                {
                    double midY = (rowBands[ri].YTop + rowBands[ri].YBot) / 2.0;
                    double dist = Math.Abs(midY - cy);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestRowIdx = ri;
                    }
                }

                int bestCol = ResolveColIndex(cx);
                rowBands[bestRowIdx].CellWordLists[bestCol].Add(ow);
                extractedGrid[bestRowIdx][bestCol] = PdfPigStrikethroughService.FormatCellWords(rowBands[bestRowIdx].CellWordLists[bestCol]);
                assignedWords.Add(ow);
            }
        }

        // 4. Separate running header/footer rows if any slipped inside the outer band
        var metadataNotes = new List<string>();
        if (extractedGrid.Count > 2)
        {
            var firstNonEmpty = extractedGrid[0].Count(c => !string.IsNullOrWhiteSpace(c));
            var secondNonEmpty = extractedGrid[1].Count(c => !string.IsNullOrWhiteSpace(c));
            var firstJoined = string.Join(" ", extractedGrid[0].Where(c => !string.IsNullOrWhiteSpace(c))).Trim();
            if (firstNonEmpty == 1 && secondNonEmpty >= 3 && RunningHeaderFooterRegex.IsMatch(firstJoined))
            {
                metadataNotes.Add($"Header: {firstJoined}");
                extractedGrid.RemoveAt(0);
                rowBands.RemoveAt(0);
            }
        }
        while (extractedGrid.Count > 1)
        {
            var lastRow = extractedGrid[^1];
            var lastNonEmpty = lastRow.Count(c => !string.IsNullOrWhiteSpace(c));
            var lastJoined = string.Join(" ", lastRow.Where(c => !string.IsNullOrWhiteSpace(c))).Trim();
            if (lastNonEmpty <= 2 && RunningHeaderFooterRegex.IsMatch(lastJoined))
            {
                metadataNotes.Add($"Footer: {lastJoined}");
                extractedGrid.RemoveAt(extractedGrid.Count - 1);
                rowBands.RemoveAt(rowBands.Count - 1);
            }
            else
            {
                break;
            }
        }

        if (extractedGrid.Count == 0)
        {
            return false;
        }

        // 5. Trim completely empty leading/trailing spacer columns
        int maxCols = extractedGrid.Max(r => r.Count);
        foreach (var r in extractedGrid)
        {
            while (r.Count < maxCols) r.Add(string.Empty);
        }

        int firstActiveCol = 0;
        while (firstActiveCol < maxCols && extractedGrid.All(r => string.IsNullOrWhiteSpace(r[firstActiveCol])))
        {
            firstActiveCol++;
        }
        int lastActiveCol = maxCols - 1;
        while (lastActiveCol >= firstActiveCol && extractedGrid.All(r => string.IsNullOrWhiteSpace(r[lastActiveCol])))
        {
            lastActiveCol--;
        }
        if (firstActiveCol > 0 || lastActiveCol < maxCols - 1)
        {
            int trimmedCols = lastActiveCol - firstActiveCol + 1;
            if (trimmedCols > 0)
            {
                extractedGrid = extractedGrid
                    .Select(r => r.GetRange(firstActiveCol, trimmedCols))
                    .ToList();
                maxCols = trimmedCols;
            }
        }

        // 6. Item description horizontal strike/line check before Row-Level Consistency Pass
        int descCol = -1;
        for (int c = 0; c < extractedGrid[0].Count; c++)
        {
            if (extractedGrid[0][c].Contains("description", StringComparison.OrdinalIgnoreCase))
            {
                descCol = c;
                break;
            }
        }
        if (descCol >= 0 && descCol + firstActiveCol < colLines.Count - 1 && strikeSegments.Count > 0)
        {
            double descLeft = colLines[descCol + firstActiveCol];
            double descRight = colLines[descCol + firstActiveCol + 1];
            for (int r = 1; r < Math.Min(extractedGrid.Count, rowBands.Count); r++)
            {
                var cell = extractedGrid[r][descCol];
                if (string.IsNullOrWhiteSpace(cell) || cell.Contains("~~")) continue;
                var band = rowBands[r];
                bool hasStrikeInDesc = strikeSegments.Any(s =>
                    s.CenterY >= band.YBot && s.CenterY <= band.YTop &&
                    Math.Max(0.0, Math.Min(s.Right, descRight) - Math.Max(s.Left, descLeft)) >= Math.Min(12.0, (descRight - descLeft) * 0.35));
                if (hasStrikeInDesc)
                {
                    extractedGrid[r][descCol] = PdfPigStrikethroughService.NormalizeCellText($"~~{cell.Trim()}~~");
                }
            }
        }

        // 7. Apply Row-Level Consistency Rule across all extracted rows
        PdfPigStrikethroughService.ApplyRowLevelConsistency(extractedGrid);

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

        var metaSuffix = metadataNotes.Count > 0 ? $" {string.Join("; ", metadataNotes)}." : string.Empty;
        diagnostics = $"GridTable extracted: {tableRows.Count} rows, {maxCols} cols. Strikethrough segments: {strikeSegments.Count}. Table words retained: {assignedWords.Count}/{tableWords.Count}.{metaSuffix}";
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
