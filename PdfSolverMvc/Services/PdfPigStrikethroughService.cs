using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Colors;

namespace PdfSolverMvc.Services;

/// <summary>
/// Dedicated strikethrough detection service for UglyToad.PdfPig.
/// Enforces character-level strike detection, strict line/row ownership,
/// guards against standalone dash/punctuation false positives,
/// and applies the row-level consistency rule for deleted rows.
/// </summary>
public static class PdfPigStrikethroughService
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

    private static readonly Regex SplitPunctSpanRegex = new(@"~~([^~]+)~~\s*([.,;:])\s*~~([^~]+)~~", RegexOptions.Compiled);
    private static readonly Regex AdjacentSpanRegex = new(@"~~([^~]+)~~\s+~~([^~]+)~~", RegexOptions.Compiled);
    private static readonly Regex SepPatternRegex = new(@"~~([^~]+)~~\s*([–—-]|/|,)\s*~~([^~]+)~~", RegexOptions.Compiled);
    private static readonly Regex SpaceBeforePunctRegex = new(@"\s+([,.;:\)])", RegexOptions.Compiled);
    private static readonly Regex SpaceAfterParenRegex = new(@"\(\s+", RegexOptions.Compiled);
    private static readonly Regex CommaSpacingRegex = new(@"([A-Za-z0-9])\s*,\s*([A-Za-z0-9])", RegexOptions.Compiled);
    private static readonly Regex AccidentalDashRegex = new(@"~~\s*([–—-]|/|\.)\s*~~", RegexOptions.Compiled);
    private static readonly Regex AlphanumericRegex = new(@"[A-Za-z0-9]", RegexOptions.Compiled);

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
    /// Collects all horizontal vector lines and thin filled rectangles across all colors,
    /// plus /StrikeOut annotations, excluding full-width table borders.
    /// </summary>
    public static List<StrikeSegment> CollectAllStrikeSegments(Page page, List<double>? horizontalBorders = null)
    {
        var raw = new List<StrikeSegment>();
        double pageWidth = page.Width > 0 ? page.Width : 600.0;
        double maxStrikeWidth = pageWidth * 0.80;

        bool IsTableBorder(double cy, double width)
        {
            if (width >= maxStrikeWidth) return true;
            // Only consider wide segments (> 120pt) as potential table border lines
            if (width >= 120.0 && horizontalBorders != null && horizontalBorders.Any(by => Math.Abs(by - cy) <= 1.2))
            {
                return true;
            }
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
                    if (r.Height <= 2.5 && r.Width > r.Height * 2.0)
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
                        if (r.Height <= 2.5 && r.Width > r.Height * 2.0)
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
    /// Checks letter-level strikethrough using relaxed 20%-80% vertical intersection band,
    /// strict table column/row isolation, and strict guards against flagging standalone punctuation.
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

            // Relaxed vertical intersection band: 20%-80% of glyph height
            double lBot = b.Bottom + 0.15 * lh;
            double lTop = b.Top - 0.15 * lh;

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

            bool isAlphanumeric = char.IsLetterOrDigit(letter.Value[0]);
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

                    // Vertical match: strikeMidY against relaxed 20%-80% vertical range
                    bool vertMatch = (seg.CenterY >= lBot && seg.CenterY <= lTop) ||
                                     (Math.Abs(seg.CenterY - cy) <= lh * 0.45);
                    if (!vertMatch) continue;

                    // Standalone punctuation/dash guard:
                    // If glyph is non-alphanumeric, require line width >= Math.Max(lw * 0.75, 6.0)
                    double segWidth = seg.Right - seg.Left;
                    if (!isAlphanumeric && segWidth < Math.Max(lw * 0.75, 6.0))
                    {
                        continue;
                    }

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
    /// Strictly guards against marking tokens without alphanumeric characters as struck.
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

                bool hasAlphanumeric = AlphanumericRegex.IsMatch(plainText);
                bool allStruck = currentChars.All(c => c.IsStruck);
                bool noneStruck = currentChars.All(c => !c.IsStruck);

                string formattedText;
                bool wordIsStruck;

                if (allStruck)
                {
                    // Strict guard: tokens without alphanumeric characters are NEVER marked as struck words
                    if (!hasAlphanumeric)
                    {
                        formattedText = plainText;
                        wordIsStruck = false;
                    }
                    else
                    {
                        formattedText = plainText;
                        wordIsStruck = true;
                    }
                }
                else if (noneStruck)
                {
                    formattedText = plainText;
                    wordIsStruck = false;
                }
                else
                {
                    // Partial token (e.g., 15-~~50~~): format inline strikethrough
                    if (!hasAlphanumeric)
                    {
                        formattedText = plainText;
                        wordIsStruck = false;
                    }
                    else
                    {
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
    /// Formats cell words with line-by-line inspection, merges adjacent struck words into single clean spans,
    /// and normalizes punctuation spacing.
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
        var merged = MergeAdjacentStruckMarkdown(fullCell);
        return NormalizeCellText(merged);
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
    /// Post-process regex to merge any adjacent struck spans:
    /// e.g. "~~PROCESS~~ - ~~WET~~ ~~SOUR~~" into "~~PROCESS - WET SOUR~~"
    /// </summary>
    public static string MergeAdjacentStruckMarkdown(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains("~~")) return text;

        string current = text;
        string prev;
        do
        {
            prev = current;
            current = SepPatternRegex.Replace(current, "~~$1 $2 $3~~");
            current = AdjacentSpanRegex.Replace(current, "~~$1 $2~~");
        } while (current != prev);

        return current;
    }

    /// <summary>
    /// Normalizes cell text for export and display:
    /// 1. Merges split markdown spans around punctuation (~~3~~.~~0~~ -> ~~3.0~~)
    /// 2. Removes spaces before punctuation (, . ; : )) and after (
    /// 3. Normalizes comma spacing in number/token lists (19 , 23 -> 19,23)
    /// 4. Strips accidental standalone dashes/punctuation from ~~...~~ (~~-~~ -> -)
    /// </summary>
    public static string NormalizeCellText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        string current = text;
        string prev;

        // 1. Merge struck spans separated by punctuation (e.g. ~~3~~.~~0~~ -> ~~3.0~~)
        do
        {
            prev = current;
            current = SplitPunctSpanRegex.Replace(current, "~~$1$2$3~~");
            current = AdjacentSpanRegex.Replace(current, "~~$1 $2~~");
        } while (current != prev);

        // 2. Remove spaces before punctuation (, . ; : ))
        current = SpaceBeforePunctRegex.Replace(current, "$1");

        // 3. Remove spaces after (
        current = SpaceAfterParenRegex.Replace(current, "(");

        // 4. Remove space around comma between alphanumeric tokens (e.g. 19 , 23 -> 19,23, BW , RF -> BW,RF)
        current = CommaSpacingRegex.Replace(current, "$1,$2");

        // 5. Strip accidental standalone dashes/punctuation from ~~...~~
        current = AccidentalDashRegex.Replace(current, "$1");

        // If entire trimmed token is just a dash or punctuation, ensure it has NO ~~ wrappers
        var trimmed = current.Trim();
        if (trimmed == "~~-~~" || trimmed == "~~–~~" || trimmed == "~~—~~" || trimmed == "~~/~~" || trimmed == "~~.~~")
        {
            current = trimmed.Replace("~~", "");
        }

        return current.Trim();
    }

    /// <summary>
    /// Enforces the Row-Level Consistency Rule:
    /// If a horizontal strike line spans across a row (or Remarks column is 'Deleted' and
    /// at least one or >=50% of alphanumeric cells are struck), verify and consistently
    /// apply ~~...~~ to all alphanumeric cells in that row—while keeping placeholder dashes (-) plain.
    /// </summary>
    public static void ApplyRowLevelConsistency(List<List<string>> rows)
    {
        if (rows == null || rows.Count <= 1) return;

        // Find Remarks column index from header row
        int remarksCol = -1;
        var header = rows[0];
        for (int c = 0; c < header.Count; c++)
        {
            if (header[c].Contains("Remarks", StringComparison.OrdinalIgnoreCase) ||
                header[c].Contains("Remark", StringComparison.OrdinalIgnoreCase))
            {
                remarksCol = c;
                break;
            }
        }

        for (int r = 1; r < rows.Count; r++)
        {
            var row = rows[r];
            if (row == null || row.Count == 0) continue;

            bool remarksDeleted = remarksCol >= 0 && remarksCol < row.Count &&
                                  row[remarksCol].Contains("Deleted", StringComparison.OrdinalIgnoreCase);

            var alphaCells = row
                .Select((text, idx) => (text, idx))
                .Where(pair => pair.idx != remarksCol && AlphanumericRegex.IsMatch(pair.text))
                .ToList();

            int struckAlphaCount = alphaCells.Count(pair => pair.text.Contains("~~"));
            double struckRatio = alphaCells.Count > 0 ? (double)struckAlphaCount / alphaCells.Count : 0.0;

            bool isDeletedRow = remarksDeleted || struckRatio >= 0.50;

            if (isDeletedRow)
            {
                for (int c = 0; c < row.Count; c++)
                {
                    if (c == remarksCol) continue; // Keep "Deleted" text as is

                    string cell = row[c];
                    if (string.IsNullOrWhiteSpace(cell)) continue;

                    // If cell has no alphanumeric characters (e.g. standalone "-", "/"), ensure it stays plain
                    if (!AlphanumericRegex.IsMatch(cell))
                    {
                        row[c] = NormalizeCellText(cell.Replace("~~", ""));
                    }
                    else
                    {
                        // Cell has alphanumeric characters. Consistently apply ~~...~~
                        if (!cell.Contains("~~"))
                        {
                            row[c] = NormalizeCellText($"~~{cell.Trim()}~~");
                        }
                        else
                        {
                            // If partially struck (e.g., "~~PROCESS~~ AMINE"), strike entire cell
                            string unmasked = cell.Replace("~~", "").Trim();
                            row[c] = NormalizeCellText($"~~{unmasked}~~");
                        }
                    }
                }
            }
            else
            {
                // Active row: ensure all cells are properly normalized and dashes are plain
                for (int c = 0; c < row.Count; c++)
                {
                    row[c] = NormalizeCellText(row[c]);
                }
            }
        }
    }
}
