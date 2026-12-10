using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace PdfSolverMvc.Services;

// Extracts bordered PDF tables using detected row and column lines.
public static class PdfPigGridExtractor
{
    public sealed record VerticalLineSegment(double X, double YBottom, double YTop);

    private static readonly Regex RunningHeaderFooterRegex = new(
        @"^(?:DEP\b.*\b|Page\s+\d+\s+of\s+\d+|\d+\s+of\s+\d+|M\d[A-Z0-9-]{4,}.*|Metric\s+units\b.*|ISO\s+13709.*|API\s+Standard\s+610.*|©\s*ISO\s*\d{4}.*|Copyright\s+American\s+Petroleum\s+Institute.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool TryExtractGridTable(
        Page page,
        IReadOnlyList<Letter> letters,
        out string alignedText,
        out List<List<string>> tableRows,
        out string? diagnostics,
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment>? extraStrikeSegments = null)
    {
        alignedText = string.Empty;
        tableRows = new List<List<string>>();
        diagnostics = null;

        if (letters.Count == 0)
        {
            return false;
        }

        var cleanLetters = PdfPigStrikethroughService.FilterNoiseLetters(page, letters);

        var datasheetStrikes = PdfPigStrikethroughService.CollectAllStrikeSegments(page);
        if (extraStrikeSegments is { Count: > 0 })
        {
            MergeMissingStrikeSegments(datasheetStrikes, extraStrikeSegments);
        }
        if (PdfDatasheetExtractor.TryExtractFormDatasheet(page, cleanLetters, datasheetStrikes, out alignedText, out tableRows, out diagnostics))
        {
            return true;
        }

        PdfPigStrikethroughService.ExtractGridLineCandidates(page, cleanLetters, out var rowLines, out var colLines, out var verticalSegments);

        if (rowLines.Count < 4 || colLines.Count < 3)
        {
            return false;
        }

        // Collect strike segments, excluding table borders and full-table-width gridlines
        double detectedTableWidth = colLines[^1] - colLines[0];
        var strikeSegments = PdfPigStrikethroughService.CollectAllStrikeSegments(page, rowLines, detectedTableWidth);
        if (extraStrikeSegments is { Count: > 0 })
        {
            MergeMissingStrikeSegments(strikeSegments, extraStrikeSegments, rowLines);
        }

        // Character-level glyph strikethrough check with vertical column and horizontal row isolation
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(cleanLetters, strikeSegments, colLines, rowLines);
        var allWords = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs, colLines, verticalSegments);
        if (allWords.Any(w => w.Text.Equals("SHEET", StringComparison.OrdinalIgnoreCase) ||
                              w.Text.Equals("PROPOSALS", StringComparison.OrdinalIgnoreCase) ||
                              w.Text.Equals("CONSTRUCTION", StringComparison.OrdinalIgnoreCase) ||
                              w.Text.Equals("MATERIALS", StringComparison.OrdinalIgnoreCase) ||
                              w.Text.Equals("REQUIREMENTS", StringComparison.OrdinalIgnoreCase)))
        {
            PdfDatasheetExtractor.InjectTinyVectorCheckboxSymbols(page, allWords);
        }

        return TryExtractGridTableFromWordsAndLines(
            page.Width,
            page.Height,
            allWords,
            rowLines,
            colLines,
            verticalSegments,
            strikeSegments,
            out alignedText,
            out tableRows,
            out diagnostics);
    }

    internal static void TrimDetachedOuterRowLines(
        double pageHeight,
        List<double> rowLines,
        List<double> colLines,
        List<(double X, double YBottom, double YTop)> verticalSegments)
    {
        if (rowLines.Count < 4 || colLines.Count < 2) return;

        int CountVerticalWallsInBand(double yLow, double yHigh, bool interiorOnly)
        {
            double minSpan = Math.Clamp((yHigh - yLow) * 0.35, 6.0, 28.0);
            var cols = interiorOnly && colLines.Count >= 4
                ? colLines.Skip(1).Take(colLines.Count - 2)
                : colLines;
            return cols.Count(cx => verticalSegments.Any(v =>
                Math.Abs(v.X - cx) <= 4.0 &&
                (Math.Min(v.YTop, yHigh) - Math.Max(v.YBottom, yLow)) >= minSpan));
        }

        while (rowLines.Count >= 4)
        {
            double topY = rowLines[0];
            double nextY = rowLines[1];
            bool unenclosed = CountVerticalWallsInBand(nextY + 2.0, topY - 2.0, interiorOnly: false) < 2;
            bool figureOuterFrame = (topY - nextY) > 55.0 &&
                                    colLines.Count >= 4 &&
                                    CountVerticalWallsInBand(nextY + 2.0, topY - 2.0, interiorOnly: true) == 0;
            if (figureOuterFrame || (unenclosed && (topY - nextY > 45.0 || topY >= pageHeight * 0.90)))
            {
                rowLines.RemoveAt(0);
            }
            else
            {
                break;
            }
        }
        while (rowLines.Count >= 4)
        {
            double botY = rowLines[^1];
            double prevY = rowLines[^2];
            bool unenclosed = CountVerticalWallsInBand(botY + 2.0, prevY - 2.0, interiorOnly: false) < 2;
            bool figureOuterFrame = (prevY - botY) > 55.0 &&
                                    colLines.Count >= 4 &&
                                    CountVerticalWallsInBand(botY + 2.0, prevY - 2.0, interiorOnly: true) == 0;
            if (figureOuterFrame || (unenclosed && (prevY - botY > 55.0 || botY <= pageHeight * 0.08)))
            {
                rowLines.RemoveAt(rowLines.Count - 1);
            }
            else
            {
                break;
            }
        }
    }

    internal static bool TryExtractGridTableFromWordsAndLines(
        double pageWidth,
        double pageHeight,
        List<PdfPigStrikethroughService.WordBox> allWords,
        List<double> rawRowLines,
        List<double> rawColLines,
        List<(double X, double YBottom, double YTop)> verticalSegments,
        List<PdfPigStrikethroughService.StrikeSegment> strikeSegments,
        out string alignedText,
        out List<List<string>> tableRows,
        out string? diagnostics)
    {
        alignedText = string.Empty;
        tableRows = new List<List<string>>();
        diagnostics = null;

        var rowLines = new List<double>(rawRowLines);
        var colLines = new List<double>(rawColLines);
        TrimDetachedOuterRowLines(pageHeight, rowLines, colLines, verticalSegments);

        if (rowLines.Count < 4 || colLines.Count < 3)
        {
            return false;
        }

        double tableTop = rowLines[0];
        double tableBottom = rowLines[^1];
        double tableLeft = colLines[0];
        double tableRight = colLines[^1];

        // Filter extreme top/bottom outer-margin running boilerplate words before cell mapping
        allWords = allWords.Where(w =>
        {
            if (pageHeight <= 0 || (w.Bottom < pageHeight * 0.935 && w.Top > pageHeight * 0.065)) return true;
            var t = w.Text.Replace("~~", "").Trim();
            if (t is "ISO" or "API" or "Standard" or "610" or "/" or "13709" or "13709:2003(E)" or "Copyright" or "American" or "Petroleum" or "Institute" or "©" or "2003" or "—" or "All" or "rights" or "reserved" or "Provided" or "by" or "IHS" or "under" or "license" or "with")
                return false;
            return !Regex.IsMatch(t, @"^\d{1,3}$");
        }).ToList();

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
                var wordsInPair = upperHeaderWords
                    .Where(w => w.Left >= colLines[c] && w.Right <= colLines[c + 2])
                    .ToList();
                bool hasStraddlingWord = wordsInPair.Any(w => w.Left < boundaryX - 0.5 && w.Right > boundaryX + 0.5);

                var lowerWordsC = headerWords.Where(w => (w.Bottom + w.Top) / 2.0 < hMid &&
                                                         (w.Left + w.Right) / 2.0 >= colLines[c] &&
                                                         (w.Left + w.Right) / 2.0 < boundaryX).ToList();
                var lowerWordsC1 = headerWords.Where(w => (w.Bottom + w.Top) / 2.0 < hMid &&
                                                          (w.Left + w.Right) / 2.0 >= boundaryX &&
                                                          (w.Left + w.Right) / 2.0 < colLines[c + 2]).ToList();

                string subC = PdfPigStrikethroughService.FormatCellWords(lowerWordsC);
                string subC1 = PdfPigStrikethroughService.FormatCellWords(lowerWordsC1);
                bool isMinMaxPair = subC.Contains("Min", StringComparison.OrdinalIgnoreCase) &&
                                    subC1.Contains("Max", StringComparison.OrdinalIgnoreCase);

                if (!hasStraddlingWord && !isMinMaxPair) continue;

                string parentCandidate = PdfPigStrikethroughService.FormatCellWords(wordsInPair);
                if (parentCandidate.Contains("Design", StringComparison.OrdinalIgnoreCase) ||
                    parentCandidate.Contains("Temp", StringComparison.OrdinalIgnoreCase) ||
                    parentCandidate.Contains("Pressure", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(subC) && !string.IsNullOrWhiteSpace(subC1))
                    {
                        headerCells[c] = PdfPigStrikethroughService.NormalizeCellText($"{parentCandidate} {subC}".Trim());
                        headerCells[c + 1] = PdfPigStrikethroughService.NormalizeCellText($"{parentCandidate} {subC1}".Trim());
                        c++;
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

            // Split tall unruled multi-row blocks (e.g. datasheet sections with sequential numbered lines 26..39, 43..63)
            var subRowWordSlices = TrySplitUnruledMultiRowBand(rowWords, yTop - yBot, numCols, ResolveColIndex);
            foreach (var sliceWords in subRowWordSlices)
            {
                var cellWordLists = Enumerable.Range(0, numCols)
                    .Select(_ => new List<PdfPigStrikethroughService.WordBox>())
                    .ToList();

                foreach (var rw in sliceWords.Words)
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
                    rowBands.Add((sliceWords.Top, sliceWords.Bot, cellWordLists));
                }
            }
        }

        // Snap any unassigned table words to the nearest row and column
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

        // Reject outer-frame / cover / title-box false positives and coarse <=10 col frames trapping a 2-zone split page.
        // Keep genuine multi-column bordered tables (e.g. >= 7 uniform full-height columns like API 610 Table H.2).
        int bodyWordCount = allWords.Count(w =>
            w.Bottom < pageHeight * 0.935 && w.Top > pageHeight * 0.065);
        int maxPopulatedInAnyRow = extractedGrid.Count > 0
            ? extractedGrid.Max(r => r.Count(c => !string.IsNullOrWhiteSpace(c)))
            : 0;
        if (maxCols < 2 || extractedGrid.Count < 2 ||
            (bodyWordCount >= 25 && tableWords.Count < bodyWordCount * 0.35) ||
            (bodyWordCount < 45 && extractedGrid.Count <= 5 && maxCols >= 3 && maxPopulatedInAnyRow <= 2))
        {
            return false;
        }

        double tableSpanY = Math.Max(1.0, tableTop - tableBottom);
        int fullHeightColWalls = colLines.Count(cx =>
            verticalSegments.Where(v => Math.Abs(v.X - cx) <= 4.0)
                .Sum(v => Math.Max(0.0, Math.Min(v.YTop, tableTop) - Math.Max(v.YBottom, tableBottom))) >= tableSpanY * 0.55);

        if (maxCols <= 10 && fullHeightColWalls < 7 && pageWidth > 0 && bodyWordCount >= 40)
        {
            var bodyOnly = allWords
                .Where(w => w.Bottom < pageHeight * 0.91 && w.Top > pageHeight * 0.07)
                .ToList();
            bool isNotesSheet = bodyOnly.Any(w =>
                w.Text.Equals("NOTES:", StringComparison.OrdinalIgnoreCase) && w.Left < pageWidth * 0.12);
            if (!isNotesSheet && bodyOnly.Count >= 30)
            {
                for (double gx = pageWidth * 0.34; gx <= pageWidth * 0.64; gx += 4.0)
                {
                    if (bodyOnly.Count(w => w.Left < gx && w.Right > gx) == 0)
                    {
                        double leftMax = bodyOnly.Where(w => w.Right <= gx).Select(w => w.Right).DefaultIfEmpty(0).Max();
                        double rightMin = bodyOnly.Where(w => w.Left >= gx).Select(w => w.Left).DefaultIfEmpty(pageWidth).Min();
                        if (rightMin - leftMax >= 8.0 &&
                            bodyOnly.Count(w => w.Right <= gx) >= 10 &&
                            bodyOnly.Count(w => w.Left >= gx) >= 10)
                        {
                            return false;
                        }
                    }
                }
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
                var descWords = band.CellWordLists[descCol + firstActiveCol];
                if (descWords.Count == 0) continue;

                double wordsMinY = descWords.Min(w => w.Bottom);
                double wordsMaxY = descWords.Max(w => w.Top);
                int distinctLines = descWords
                    .Select(w => Math.Round((w.Bottom + w.Top) / 2.0 / 6.0))
                    .Distinct()
                    .Count();

                bool hasStrikeInDesc = strikeSegments.Any(s =>
                    s.CenterY >= wordsMinY && s.CenterY <= wordsMaxY &&
                    Math.Max(0.0, Math.Min(s.Right, descRight) - Math.Max(s.Left, descLeft)) >=
                        (distinctLines <= 1 ? Math.Min(12.0, (descRight - descLeft) * 0.35) : (descRight - descLeft) * 0.60));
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

    private static List<(double Top, double Bot, List<PdfPigStrikethroughService.WordBox> Words)> TrySplitUnruledMultiRowBand(
        List<PdfPigStrikethroughService.WordBox> rowWords,
        double bandHeight,
        int numCols,
        Func<double, int> resolveCol)
    {
        if (rowWords.Count == 0) return new();

        double bandTop = rowWords.Max(w => w.Top);
        double bandBot = rowWords.Min(w => w.Bottom);
        if (bandHeight < 24.0 || numCols < 4)
        {
            return new() { (bandTop, bandBot, rowWords) };
        }

        // Detect stacked line numbers in left-most column (col 0) separated vertically
        var lineNumAnchors = rowWords
            .Where(w => resolveCol((w.Left + w.Right) / 2.0) == 0 &&
                        Regex.IsMatch(w.Text.Replace("~~", "").Trim(), @"^\d{1,3}$"))
            .OrderByDescending(w => (w.Bottom + w.Top) / 2.0)
            .ToList();

        if (lineNumAnchors.Count < 3)
        {
            return new() { (bandTop, bandBot, rowWords) };
        }

        var distinctAnchorYs = new List<double>();
        foreach (var anc in lineNumAnchors)
        {
            double cy = (anc.Bottom + anc.Top) / 2.0;
            if (distinctAnchorYs.Count == 0 || Math.Abs(distinctAnchorYs[^1] - cy) >= 5.5)
            {
                distinctAnchorYs.Add(cy);
            }
        }

        if (distinctAnchorYs.Count < 3)
        {
            return new() { (bandTop, bandBot, rowWords) };
        }

        var buckets = Enumerable.Range(0, distinctAnchorYs.Count)
            .Select(_ => new List<PdfPigStrikethroughService.WordBox>())
            .ToList();

        foreach (var w in rowWords)
        {
            double wy = (w.Bottom + w.Top) / 2.0;
            int bestIdx = 0;
            double bestDist = double.MaxValue;
            for (int k = 0; k < distinctAnchorYs.Count; k++)
            {
                double d = Math.Abs(distinctAnchorYs[k] - wy);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = k;
                }
            }
            buckets[bestIdx].Add(w);
        }

        return buckets
            .Where(b => b.Count > 0)
            .Select(b => (b.Max(w => w.Top), b.Min(w => w.Bottom), b))
            .ToList();
    }

    internal static void MergeMissingStrikeSegments(
        List<PdfPigStrikethroughService.StrikeSegment> target,
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment> extras,
        IReadOnlyList<double>? rowBorders = null)
    {
        foreach (var ex in extras)
        {
            if (rowBorders != null && rowBorders.Any(by => Math.Abs(by - ex.CenterY) <= 1.2))
            {
                continue;
            }
            double exWidth = Math.Max(1.0, ex.Right - ex.Left);
            bool alreadyCovered = target.Any(t =>
            {
                if (Math.Abs(t.CenterY - ex.CenterY) > 2.2) return false;
                double overlap = Math.Max(0.0, Math.Min(t.Right, ex.Right) - Math.Max(t.Left, ex.Left));
                return overlap >= 0.55 * exWidth;
            });
            if (!alreadyCovered)
            {
                target.Add(ex);
            }
        }
    }
}
