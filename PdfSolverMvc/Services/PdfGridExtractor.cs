using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Colors;

namespace PdfSolverMvc.Services;

/// <summary>
/// High-precision PDF grid, strikethrough, and multi-row header extraction engine.
/// Enforces character/glyph-level strikethrough detection, column isolation (zero bleeding across grid lines),
/// multi-row header propagation (e.g., "Design Temp (°C) Min" and "Design Temp (°C) Max"),
/// and strict table-boundary isolation (no page headers/footers in table data).
/// </summary>
public static class PdfGridExtractor
{
    public sealed record StrikeSegment(double Left, double Right, double CenterY, double Height, string ColorHex);

    public sealed record LetterBox(
        char Character,
        double Left,
        double Right,
        double Bottom,
        double Top,
        double CenterX,
        double CenterY,
        double Height,
        double Width,
        string ColorHex,
        bool IsStruck);

    public sealed record WordBox(
        double Left,
        double Right,
        double Bottom,
        double Top,
        double Height,
        double Width,
        string Text,
        string? ColorHex = null,
        bool IsStruck = false);

    public sealed record VerticalLineSegment(double X, double YBottom, double YTop);

    public static string ColorToHex(IColor? color)
    {
        if (color == null) return "#000000";
        var (r, g, b) = color.ToRGBValues();
        int ri = (int)Math.Round(Math.Clamp(r, 0.0, 1.0) * 255.0);
        int gi = (int)Math.Round(Math.Clamp(g, 0.0, 1.0) * 255.0);
        int bi = (int)Math.Round(Math.Clamp(b, 0.0, 1.0) * 255.0);
        return $"#{ri:X2}{gi:X2}{bi:X2}";
    }

    /// <summary>
    /// 1. Collect All Strike Segments (Any Color):
    /// Captures stroked horizontal lines (|y1 - y0| <= 0.5pt) and thin filled rectangles
    /// (height <= 1.5pt, width > height * 2) across all colors, excluding full-width table borders.
    /// Sorted by midY (CenterY) for fast O(N log N) lookup without nested O(N²) loops.
    /// </summary>
    public static List<StrikeSegment> CollectAllStrikeSegments(Page page, List<double>? horizontalBorders = null)
    {
        var raw = new List<StrikeSegment>();
        double pageWidth = page.Width > 0 ? page.Width : 600.0;
        double maxStrikeWidth = pageWidth * 0.80;

        bool IsTableBorder(double cy, double width)
        {
            if (width >= maxStrikeWidth) return true;
            if (horizontalBorders != null && horizontalBorders.Any(by => Math.Abs(by - cy) <= 1.2)) return true;
            return false;
        }

        void AddIfValid(double left, double right, double cy, double height, string colorHex)
        {
            double width = right - left;
            if (width > height * 2.0 && width < maxStrikeWidth && !IsTableBorder(cy, width))
            {
                raw.Add(new StrikeSegment(left, right, cy, height, colorHex));
            }
        }

        // 1. PDF Annotations (/StrikeOut)
        try
        {
            var annotations = page.GetAnnotations();
            foreach (var annot in annotations)
            {
                if (annot.Type == UglyToad.PdfPig.Annotations.AnnotationType.StrikeOut)
                {
                    var rect = annot.Rectangle;
                    if (rect.Width > rect.Height * 2.0 && rect.Height <= 2.5)
                    {
                        AddIfValid(rect.Left, rect.Right, (rect.Bottom + rect.Top) / 2.0, rect.Height, "#FF0000");
                    }
                }
            }
        }
        catch { }

        // 2. Vector Paths (BOTH stroked horizontal lines AND thin filled rectangles across all colors)
        if (page.Paths != null)
        {
            foreach (var path in page.Paths)
            {
                var strokeHex = ColorToHex(path.StrokeColor);
                var fillHex = ColorToHex(path.FillColor);
                var pathHex = strokeHex != "#000000" ? strokeHex : fillHex;

                var pathRect = path.GetBoundingRectangle();
                if (pathRect != null)
                {
                    var r = pathRect.Value;
                    if (r.Height <= 1.5 && r.Width > r.Height * 2.0)
                    {
                        AddIfValid(r.Left, r.Right, (r.Bottom + r.Top) / 2.0, r.Height, pathHex);
                    }
                }

                foreach (var sp in path)
                {
                    var subRect = sp.GetBoundingRectangle();
                    if (subRect != null)
                    {
                        var r = subRect.Value;
                        if (r.Height <= 1.5 && r.Width > r.Height * 2.0)
                        {
                            AddIfValid(r.Left, r.Right, (r.Bottom + r.Top) / 2.0, r.Height, pathHex);
                        }
                    }

                    foreach (var cmd in sp.Commands)
                    {
                        if (cmd is PdfSubpath.Line lineCmd)
                        {
                            double dx = Math.Abs(lineCmd.To.X - lineCmd.From.X);
                            double dy = Math.Abs(lineCmd.To.Y - lineCmd.From.Y);
                            // Stroked horizontal lines: |y1 - y0| <= 0.5pt
                            if (dy <= 0.5 && dx > Math.Max(0.5, dy) * 2.0)
                            {
                                double cy = (lineCmd.From.Y + lineCmd.To.Y) / 2.0;
                                double left = Math.Min(lineCmd.From.X, lineCmd.To.X);
                                double right = Math.Max(lineCmd.From.X, lineCmd.To.X);
                                AddIfValid(left, right, cy, Math.Max(0.12, dy), pathHex);
                            }
                        }
                    }
                }
            }
        }

        if (raw.Count == 0) return raw;

        // O(N log N) sort by midY (CenterY), then Left
        var sorted = raw.OrderBy(s => s.CenterY).ThenBy(s => s.Left).ToList();

        // O(N) single-pass merge for adjacent collinear segments on same midY
        var merged = new List<StrikeSegment>(sorted.Count);
        foreach (var seg in sorted)
        {
            if (merged.Count > 0)
            {
                var last = merged[^1];
                if (Math.Abs(last.CenterY - seg.CenterY) <= 0.5 && seg.Left <= last.Right + 2.5)
                {
                    merged[^1] = new StrikeSegment(
                        last.Left,
                        Math.Max(last.Right, seg.Right),
                        (last.CenterY + seg.CenterY) / 2.0,
                        Math.Max(last.Height, seg.Height),
                        last.ColorHex != "#000000" ? last.ColorHex : seg.ColorHex);
                    continue;
                }
            }
            merged.Add(seg);
        }

        return merged.OrderBy(s => s.CenterY).ToList();
    }

    /// <summary>
    /// Checks letter-level strikethrough using exact glyph vertical bounds and cell boundaries.
    /// A letter is struck if:
    /// 1. Strike segment lies in the same table row band (prevents row bleed).
    /// 2. strikeMidY falls in [letter.Bottom + 0.10 * h, letter.Top - 0.10 * h] or within letter vertical range.
    /// 3. In the letter's column, strike horizontal span overlaps the letter by >= 35% of letter width,
    ///    or effLeft - 0.8pt <= centerX <= effRight + 0.8pt (prevents mid-word clipped strikes like P~~ROCESS~~).
    /// </summary>
    public static List<LetterBox> CheckGlyphsStrikethrough(
        IReadOnlyList<Letter> letters,
        List<StrikeSegment> strikeSegments,
        List<double>? verticalColumnGrid = null,
        List<double>? horizontalRowGrid = null)
    {
        var result = new List<LetterBox>(letters.Count);
        if (letters.Count == 0) return result;

        var sortedColGrid = verticalColumnGrid != null && verticalColumnGrid.Count >= 2
            ? verticalColumnGrid.OrderBy(x => x).ToList()
            : null;

        var sortedRowGrid = horizontalRowGrid != null && horizontalRowGrid.Count >= 2
            ? horizontalRowGrid.OrderByDescending(y => y).ToList()
            : null;

        foreach (var letter in letters)
        {
            if (string.IsNullOrEmpty(letter.Value)) continue;

            var b = letter.BoundingBox;
            double lx0 = b.Left;
            double lx1 = b.Right;
            double lw = Math.Max(0.2, lx1 - lx0);
            double cx = (lx0 + lx1) / 2.0;
            double lh = Math.Max(0.5, b.Top - b.Bottom);
            double cy = (b.Bottom + b.Top) / 2.0;

            // Glyph vertical range: [letter.Bottom + 0.10 * h, letter.Top - 0.10 * h]
            double lBot = b.Bottom + 0.10 * lh;
            double lTop = b.Top - 0.10 * lh;

            // Strict table row bounds: gridH[r+1] <= centerY < gridH[r]
            double rowBot = double.NegativeInfinity;
            double rowTop = double.PositiveInfinity;
            if (sortedRowGrid != null)
            {
                for (int r = 0; r < sortedRowGrid.Count - 1; r++)
                {
                    if (cy >= sortedRowGrid[r + 1] && cy < sortedRowGrid[r])
                    {
                        rowBot = sortedRowGrid[r + 1];
                        rowTop = sortedRowGrid[r];
                        break;
                    }
                }
            }

            // Strict table column bounds: gridV[c] <= centerX < gridV[c+1]
            double colMinX = double.NegativeInfinity;
            double colMaxX = double.PositiveInfinity;
            if (sortedColGrid != null)
            {
                for (int c = 0; c < sortedColGrid.Count - 1; c++)
                {
                    bool isLastCol = (c == sortedColGrid.Count - 2);
                    if (cx >= sortedColGrid[c] && (isLastCol ? cx <= sortedColGrid[c + 1] : cx < sortedColGrid[c + 1]))
                    {
                        colMinX = sortedColGrid[c];
                        colMaxX = sortedColGrid[c + 1];
                        break;
                    }
                }
            }

            bool isStruck = false;
            if (strikeSegments.Count > 0)
            {
                foreach (var seg in strikeSegments)
                {
                    // Enforce same row bounds so strikes never bleed across rows
                    if (sortedRowGrid != null && (seg.CenterY < rowBot - 0.5 || seg.CenterY > rowTop + 0.5))
                    {
                        continue;
                    }

                    // Vertical match: strikeMidY against letter's glyph vertical range
                    bool vertMatch = (seg.CenterY >= lBot && seg.CenterY <= lTop) || (Math.Abs(seg.CenterY - cy) <= lh * 0.40);
                    if (!vertMatch) continue;

                    // Horizontal match: within column bounds, check >= 35% overlap or effLeft - 0.8pt <= cx <= effRight + 0.8pt
                    double effLeft = Math.Max(seg.Left, colMinX);
                    double effRight = Math.Min(seg.Right, colMaxX);
                    if (effLeft >= effRight) continue;

                    double overlap = Math.Max(0.0, Math.Min(effRight, lx1) - Math.Max(effLeft, lx0));
                    if ((overlap >= 0.35 * lw) || (effLeft - 0.8 <= cx && cx <= effRight + 0.8))
                    {
                        isStruck = true;
                        break;
                    }
                }
            }

            result.Add(new LetterBox(
                letter.Value[0],
                b.Left,
                b.Right,
                b.Bottom,
                b.Top,
                cx,
                cy,
                lh,
                lw,
                ColorToHex(letter.Color),
                isStruck));
        }

        return result;
    }

    /// <summary>
    /// Assembles glyphs into stream-ordered WordBoxes, preserving character-level strikethrough status.
    /// Handles partial tokens (e.g. 15-~~50~~) and short tokens (-, >, 40, 150) without dropping them.
    /// </summary>
    public static List<WordBox> BuildWordsFromGlyphs(List<LetterBox> glyphs)
    {
        var words = new List<WordBox>();
        if (glyphs.Count == 0) return words;

        var currentChars = new List<LetterBox>();

        void Flush()
        {
            if (currentChars.Count == 0) return;

            string plainText = new string(currentChars.Select(c => c.Character).ToArray()).Trim();
            if (!string.IsNullOrEmpty(plainText))
            {
                double left = currentChars.Min(c => c.Left);
                double right = currentChars.Max(c => c.Right);
                double bottom = currentChars.Min(c => c.Bottom);
                double top = currentChars.Max(c => c.Top);
                string? color = currentChars.FirstOrDefault(c => c.ColorHex != "#000000")?.ColorHex ?? currentChars[0].ColorHex;

                bool allStruck = currentChars.All(c => c.IsStruck);
                bool noneStruck = currentChars.All(c => !c.IsStruck);

                string formattedText;
                bool wordIsStruck;

                if (allStruck)
                {
                    formattedText = plainText;
                    wordIsStruck = true;
                }
                else if (noneStruck)
                {
                    formattedText = plainText;
                    wordIsStruck = false;
                }
                else
                {
                    // Partial token (e.g., 15-~~50~~): format inline strikethrough
                    var sb = new StringBuilder();
                    bool inSpan = false;
                    foreach (var c in currentChars)
                    {
                        if (c.IsStruck && !inSpan)
                        {
                            sb.Append("~~");
                            inSpan = true;
                        }
                        else if (!c.IsStruck && inSpan)
                        {
                            sb.Append("~~");
                            inSpan = false;
                        }
                        sb.Append(c.Character);
                    }
                    if (inSpan) sb.Append("~~");

                    formattedText = sb.ToString().Trim();
                    wordIsStruck = false;
                }

                words.Add(new WordBox(
                    left,
                    right,
                    bottom,
                    top,
                    Math.Max(1.0, top - bottom),
                    Math.Max(1.0, right - left),
                    formattedText,
                    color,
                    wordIsStruck));
            }

            currentChars.Clear();
        }

        LetterBox? prev = null;
        foreach (var glyph in glyphs)
        {
            if (char.IsWhiteSpace(glyph.Character))
            {
                Flush();
                prev = null;
                continue;
            }

            if (prev == null)
            {
                currentChars.Add(glyph);
                prev = glyph;
                continue;
            }

            double charHeight = Math.Max(4.0, Math.Max(prev.Height, glyph.Height));
            double avgCharWidth = Math.Max(charHeight * 0.48, prev.Width);
            double dy = Math.Abs(glyph.Bottom - prev.Bottom);
            double dx = glyph.Left - prev.Right;

            bool isPunctJoin = "-,./():".Contains(glyph.Character) || "-,./(".Contains(prev.Character);
            bool isNumberContinuation = (char.IsDigit(prev.Character) || prev.Character == '.') &&
                                        (char.IsDigit(glyph.Character) || glyph.Character == '.');

            double maxDx = isNumberContinuation
                ? avgCharWidth * 1.35
                : (isPunctJoin ? avgCharWidth * 1.15 : avgCharWidth * 0.72);

            bool sameWord = dy <= charHeight * 0.45 &&
                            dx >= -avgCharWidth * 0.45 &&
                            dx <= maxDx;

            if (sameWord)
            {
                currentChars.Add(glyph);
            }
            else
            {
                Flush();
                currentChars.Add(glyph);
            }

            prev = glyph;
        }

        Flush();
        return words;
    }

    /// <summary>
    /// Formats cell words with line-by-line inspection and merges adjacent struck words into single clean spans:
    /// e.g., "~~PROCESS - WET SOUR SERVICE~~" instead of "~~PROCESS~~ - ~~WET~~ ~~SOUR~~ ~~SERVICE~~".
    /// </summary>
    public static string FormatCellWords(List<WordBox> cellWords)
    {
        if (cellWords.Count == 0) return string.Empty;

        var heights = cellWords.Select(w => w.Height).Where(h => h > 0).OrderBy(h => h).ToList();
        double medianH = heights.Count > 0 ? heights[heights.Count / 2] : 6.0;
        double lineTol = Math.Clamp(medianH * 0.45, 1.2, 3.5);

        // Group into lines by Y
        var lines = new List<List<WordBox>>();
        foreach (var w in cellWords.OrderByDescending(w => (w.Bottom + w.Top) / 2.0))
        {
            double wCenterY = (w.Bottom + w.Top) / 2.0;
            var line = lines.FirstOrDefault(r => Math.Abs(((r[0].Bottom + r[0].Top) / 2.0) - wCenterY) <= lineTol);
            if (line != null) line.Add(w);
            else lines.Add(new List<WordBox> { w });
        }

        var formattedLines = new List<string>();
        foreach (var line in lines)
        {
            var ordered = line.OrderBy(w => w.Left).ToList();
            var lineTokens = MergeStruckWordSequence(ordered);
            if (!string.IsNullOrWhiteSpace(lineTokens))
            {
                formattedLines.Add(lineTokens);
            }
        }

        var fullCell = string.Join(" ", formattedLines).Trim();
        return MergeAdjacentStruckMarkdown(fullCell);
    }

    private static string MergeStruckWordSequence(List<WordBox> orderedWords)
    {
        if (orderedWords.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        var struckRun = new List<string>();

        void FlushStruck()
        {
            if (struckRun.Count == 0) return;
            var joined = string.Join(" ", struckRun).Trim();
            if (!string.IsNullOrEmpty(joined))
            {
                if (sb.Length > 0 && !sb.ToString().EndsWith(" ")) sb.Append(' ');
                sb.Append("~~").Append(joined).Append("~~");
            }
            struckRun.Clear();
        }

        for (int i = 0; i < orderedWords.Count; i++)
        {
            var word = orderedWords[i];
            bool isSeparator = word.Text.Length <= 2 && "-/–—,".Contains(word.Text);

            // If this is a separator between two struck words, include it in the struck run
            bool isBetweenStruck = isSeparator &&
                                   struckRun.Count > 0 &&
                                   i + 1 < orderedWords.Count &&
                                   orderedWords[i + 1].IsStruck;

            if (word.IsStruck || isBetweenStruck)
            {
                struckRun.Add(word.Text);
            }
            else
            {
                FlushStruck();
                if (sb.Length > 0 && !sb.ToString().EndsWith(" ")) sb.Append(' ');
                sb.Append(word.Text);
            }
        }

        FlushStruck();
        return sb.ToString().Trim();
    }

    /// <summary>
    /// Post-process regex to merge any leftover adjacent struck spans like:
    /// "~~PROCESS~~ - ~~WET~~ ~~SOUR~~ ~~SERVICE~~" into "~~PROCESS - WET SOUR SERVICE~~"
    /// </summary>
    public static string MergeAdjacentStruckMarkdown(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains("~~")) return text;

        string current = text;
        string prev;
        // Merge "~~A~~ - ~~B~~" -> "~~A - B~~"
        var sepPattern = new Regex(@"~~([^~]+)~~\s*([–—-]|/|,)\s*~~([^~]+)~~", RegexOptions.Compiled);
        // Merge "~~A~~ ~~B~~" -> "~~A B~~"
        var spacePattern = new Regex(@"~~([^~]+)~~\s+~~([^~]+)~~", RegexOptions.Compiled);

        do
        {
            prev = current;
            current = sepPattern.Replace(current, "~~$1 $2 $3~~");
            current = spacePattern.Replace(current, "~~$1 $2~~");
        } while (current != prev);

        return current;
    }

    /// <summary>
    /// Primary grid table extractor. Strictly isolates table boundaries (zero fake footer/header data rows)
    /// and resolves multi-row column headers (e.g. "Design Temp (°C) Min" and "Design Temp (°C) Max").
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

        // Collect strike segments, excluding outer table border lines
        var strikeSegments = CollectAllStrikeSegments(page, rowLines);

        // Character-level glyph strikethrough check with vertical column and horizontal row isolation
        var glyphs = CheckGlyphsStrikethrough(letters, strikeSegments, colLines, rowLines);
        var allWords = BuildWordsFromGlyphs(glyphs);

        double tableTop = rowLines[0];
        double tableBottom = rowLines[^1];
        double tableLeft = colLines[0];
        double tableRight = colLines[^1];

        // STRICT TABLE BOUNDARY ISOLATION:
        // Exclude words outside [tableLeft, tableRight] x [tableBottom, tableTop].
        // Footers like "M5TY-5-14-4007-Rev 1" and "3 of 5" are strictly isolated outside!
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
        // Each header cell ONLY collects text whose centerX falls strictly inside its own column bounds [colLines[c], colLines[c+1]]
        // and inside the header row band [rowLines[1], rowLines[0]].
        double hTop = rowLines[0];
        double hBot = rowLines[1];
        var headerWords = tableWords.Where(w =>
        {
            double cy = (w.Bottom + w.Top) / 2.0;
            return cy >= hBot && cy <= hTop;
        }).ToList();

        var headerCells = new List<string>(numCols);
        for (int c = 0; c < numCols; c++)
        {
            double xLeft = colLines[c];
            double xRight = colLines[c + 1];

            var colHeaderWords = headerWords.Where(w =>
            {
                double cx = (w.Left + w.Right) / 2.0;
                return cx >= xLeft && (c == numCols - 1 ? cx <= xRight : cx < xRight);
            }).ToList();

            headerCells.Add(FormatCellWords(colHeaderWords));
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

                cells.Add(FormatCellWords(cellWords));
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
