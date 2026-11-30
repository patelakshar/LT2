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
    public sealed record StrikeSegment(
        double Left,
        double Right,
        double CenterY,
        double Height,
        string ColorHex,
        bool IsAnnotation = false);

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
        bool IsStruck,
        StrikeSegment? MatchedStrike = null);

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
    private static readonly Regex NonAlphanumericStruckRegex = new(@"~~([^~]*?)~~", RegexOptions.Compiled);
    private static readonly Regex AlphanumericRegex = new(@"[A-Za-z0-9]", RegexOptions.Compiled);
    private static readonly Regex SplitEngCodeRegex = new(@"(?<![A-Za-z0-9])([A-Z]\d{2})\s+([A-Z])(?![A-Za-z0-9])", RegexOptions.Compiled);
    private static readonly Regex NumericDnHeaderRegex = new(@"^(?:DN\s*)?\d{2,4}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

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
    /// plus /StrikeOut annotations, excluding table cell borders (within ±2.5pt of a row divider)
    /// and full-table-width gridlines.
    /// </summary>
    public static List<StrikeSegment> CollectAllStrikeSegments(
        Page page,
        List<double>? horizontalBorders = null,
        double? tableWidth = null)
    {
        var raw = new List<StrikeSegment>();
        double pageWidth = page.Width > 0 ? page.Width : 600.0;

        if (horizontalBorders == null)
        {
            DetectTableHorizontalBorders(page, out horizontalBorders, out var detectedTableWidth);
            tableWidth ??= detectedTableWidth;
        }

        double maxStrikeWidth = tableWidth.HasValue && tableWidth.Value > 0
            ? Math.Min(tableWidth.Value * 0.95, pageWidth * 0.85)
            : pageWidth * 0.80;

        bool IsTableBorder(double cy, double width, bool isAnnotation)
        {
            if (isAnnotation) return false;
            if (width >= maxStrikeWidth) return true;
            if (tableWidth.HasValue && tableWidth.Value > 0 && width >= tableWidth.Value * 0.92)
            {
                return true;
            }
            if (horizontalBorders != null && horizontalBorders.Any(by => Math.Abs(by - cy) <= 2.5))
            {
                return true;
            }
            return false;
        }

        void AddIfValid(double left, double right, double cy, double height, string colorHex, bool isAnnotation)
        {
            double width = right - left;
            if (width > height * 2.0 && !IsTableBorder(cy, width, isAnnotation))
            {
                raw.Add(new StrikeSegment(left, right, cy, height, colorHex, isAnnotation));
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
                        AddIfValid(rect.Left, rect.Right, (rect.Bottom + rect.Top) / 2.0, rect.Height, "#FF0000", isAnnotation: true);
                    }
                }
            }
        }
        catch { }

        // 2. Vector Paths (BOTH stroked horizontal lines AND thin filled rectangles across all colors)
        var paths = GetPagePaths(page);
        if (paths != null)
        {
            foreach (var path in paths)
            {
                var strokeHex = ColorToHex(path.StrokeColor);
                var fillHex = ColorToHex(path.FillColor);
                var pathHex = (path.IsFilled && !path.IsStroked)
                    ? fillHex
                    : (strokeHex != "#000000" ? strokeHex : fillHex);

                var pathRect = path.GetBoundingRectangle();
                if (pathRect != null)
                {
                    var r = pathRect.Value;
                    if (r.Height <= 3.0 && r.Width >= 6.0 && r.Width > r.Height * 2.0)
                    {
                        AddIfValid(r.Left, r.Right, (r.Bottom + r.Top) / 2.0, r.Height, pathHex, isAnnotation: false);
                    }
                }

                foreach (var sp in path)
                {
                    var subRect = sp.GetBoundingRectangle();
                    if (subRect != null)
                    {
                        var r = subRect.Value;
                        if (r.Height <= 3.0 && r.Width >= 6.0 && r.Width > r.Height * 2.0)
                        {
                            AddIfValid(r.Left, r.Right, (r.Bottom + r.Top) / 2.0, r.Height, pathHex, isAnnotation: false);
                        }
                    }

                    // Skip horizontal edges inside 2D box/cell-border subpaths that also draw vertical borders
                    bool isBoxSubpath = subRect != null &&
                                        subRect.Value.Height > 3.0 &&
                                        sp.Commands.OfType<PdfSubpath.Line>().Any(l => Math.Abs(l.To.Y - l.From.Y) > 3.0);
                    if (isBoxSubpath) continue;

                    foreach (var cmd in sp.Commands)
                    {
                        if (cmd is PdfSubpath.Line lineCmd)
                        {
                            double dx = Math.Abs(lineCmd.To.X - lineCmd.From.X);
                            double dy = Math.Abs(lineCmd.To.Y - lineCmd.From.Y);
                            // Stroked horizontal lines across all colors: |y1 - y0| <= 0.5pt
                            if (dy <= 0.5 && dx >= 4.0 && dx > Math.Max(0.5, dy) * 2.0)
                            {
                                double cy = (lineCmd.From.Y + lineCmd.To.Y) / 2.0;
                                double left = Math.Min(lineCmd.From.X, lineCmd.To.X);
                                double right = Math.Max(lineCmd.From.X, lineCmd.To.X);
                                AddIfValid(left, right, cy, Math.Max(0.12, dy), pathHex, isAnnotation: false);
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
                if (last.IsAnnotation == seg.IsAnnotation &&
                    Math.Abs(last.CenterY - seg.CenterY) <= 0.5 &&
                    seg.Left <= last.Right + 2.5)
                {
                    merged[^1] = new StrikeSegment(
                        last.Left,
                        Math.Max(last.Right, seg.Right),
                        (last.CenterY + seg.CenterY) / 2.0,
                        Math.Max(last.Height, seg.Height),
                        last.ColorHex != "#000000" ? last.ColorHex : seg.ColorHex,
                        last.IsAnnotation);
                    continue;
                }
            }
            merged.Add(seg);
        }

        return merged
            .Where(s => !IsTableBorder(s.CenterY, s.Right - s.Left, s.IsAnnotation))
            .OrderBy(s => s.CenterY)
            .ToList();
    }

    internal static IReadOnlyList<UglyToad.PdfPig.Graphics.PdfPath>? GetPagePaths(Page page)
    {
        if (page.Paths != null && page.Paths.Count > 0) return page.Paths;
#pragma warning disable CS0618
        return page.ExperimentalAccess?.Paths;
#pragma warning restore CS0618
    }

    private static void DetectTableHorizontalBorders(Page page, out List<double>? rowLines, out double? tableWidth)
    {
        rowLines = null;
        tableWidth = null;
        var paths = GetPagePaths(page);
        if (paths == null || paths.Count == 0) return;

        double pageWidth = page.Width > 0 ? page.Width : 600.0;
        double pageHeight = page.Height > 0 ? page.Height : 800.0;
        var hYs = new List<double>();
        var vXs = new List<double>();

        void InspectRect(PdfRectangle r)
        {
            if (r.Height <= 2.8 && r.Width >= pageWidth * 0.22)
            {
                hYs.Add((r.Bottom + r.Top) / 2.0);
            }
            else if (r.Width <= 2.8 && r.Height >= pageHeight * 0.10)
            {
                vXs.Add((r.Left + r.Right) / 2.0);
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
                            vXs.Add((lineCmd.From.X + lineCmd.To.X) / 2.0);
                        }
                    }
                }
            }
        }

        var clusteredRows = ClusterCoords(hYs, 2.5);
        var clusteredCols = ClusterCoords(vXs, 2.5);
        if (clusteredRows.Count >= 4 && clusteredCols.Count >= 3)
        {
            rowLines = clusteredRows;
            tableWidth = clusteredCols[^1] - clusteredCols[0];
        }
    }

    private static List<double> ClusterCoords(List<double> coords, double tolerance)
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

    /// <summary>
    /// Checks letter-level strikethrough using 25%-75% vertical mid-band,
    /// >= 65% glyph width overlap, strict table column/row isolation, and guards against flagging standalone punctuation.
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

            // Strict mid-band vertical intersection: middle 25%-75% of glyph bounding-box height
            double midBot = b.Bottom + 0.25 * lh;
            double midTop = b.Bottom + 0.75 * lh;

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
            StrikeSegment? matchedStrike = null;

            if (strikeSegments.Count > 0)
            {
                foreach (var seg in strikeSegments)
                {
                    // Enforce same row bounds so strikes never bleed across rows
                    if (sortedRowGrid != null && (seg.CenterY < rowBot - 0.5 || seg.CenterY > rowTop + 0.5))
                    {
                        continue;
                    }

                    // Strict vertical match: strikeMidY must pass through middle 25%-75% of glyph height
                    if (seg.CenterY < midBot || seg.CenterY > midTop) continue;

                    // Standalone punctuation/dash guard:
                    // If glyph is non-alphanumeric, require line width >= Math.Max(lw * 0.75, 6.0)
                    double segWidth = seg.Right - seg.Left;
                    if (!isAlphanumeric && segWidth < Math.Max(lw * 0.75, 6.0))
                    {
                        continue;
                    }

                    // Horizontal match: within column bounds, require >= 65% overlap of glyph width
                    double effLeft = Math.Max(seg.Left, colMinX);
                    double effRight = Math.Min(seg.Right, colMaxX);
                    if (effLeft >= effRight) continue;

                    double overlap = Math.Max(0.0, Math.Min(effRight, lx1) - Math.Max(effLeft, lx0));
                    if (overlap >= 0.65 * lw)
                    {
                        isStruck = true;
                        matchedStrike = seg;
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
                isStruck,
                matchedStrike));
        }

        return result;
    }

    /// <summary>
    /// Assembles glyphs into stream-ordered WordBoxes, preserving character-level strikethrough status.
    /// Enforces >= 75% word width overlap, single-character/narrow-token guards, and punctuation/dash guards.
    /// </summary>
    public static List<WordBox> BuildWordsFromGlyphs(List<LetterBox> glyphs)
    {
        if (glyphs.Count == 0) return new List<WordBox>();

        var rawEntries = new List<(
            List<LetterBox> Chars,
            string PlainText,
            double Left,
            double Right,
            double Bottom,
            double Top,
            double Height,
            double Width,
            string? ColorHex,
            bool HasAlphanumeric,
            List<StrikeSegment> MatchedStrikes)>();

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
                double height = Math.Max(1.0, top - bottom);
                double width = Math.Max(1.0, right - left);
                string? color = currentChars.FirstOrDefault(c => c.ColorHex != "#000000")?.ColorHex ?? currentChars[0].ColorHex;
                bool hasAlphanumeric = AlphanumericRegex.IsMatch(plainText);
                var matchedStrikes = currentChars
                    .Where(c => c.IsStruck && c.MatchedStrike != null)
                    .Select(c => c.MatchedStrike!)
                    .Distinct()
                    .ToList();

                rawEntries.Add((
                    new List<LetterBox>(currentChars),
                    plainText,
                    left,
                    right,
                    bottom,
                    top,
                    height,
                    width,
                    color,
                    hasAlphanumeric,
                    matchedStrikes));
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

        bool HasContinuousLineCrossingAdjacentWord(int entryIdx, StrikeSegment seg)
        {
            if (seg.IsAnnotation) return true;

            var entry = rawEntries[entryIdx];
            double entryCy = (entry.Bottom + entry.Top) / 2.0;

            for (int j = 0; j < rawEntries.Count; j++)
            {
                if (j == entryIdx) continue;
                var other = rawEntries[j];
                if (!other.HasAlphanumeric) continue;

                double otherCy = (other.Bottom + other.Top) / 2.0;
                double baselineTol = Math.Max(entry.Height, other.Height) * 0.60;
                if (Math.Abs(otherCy - entryCy) > baselineTol) continue;

                // Ensure the strike line also crosses the middle 25%-75% band and >= 65% width of the adjacent word
                double otherMidBot = other.Bottom + 0.25 * other.Height;
                double otherMidTop = other.Bottom + 0.75 * other.Height;
                if (seg.CenterY < otherMidBot || seg.CenterY > otherMidTop) continue;

                double otherOverlap = Math.Max(0.0, Math.Min(seg.Right, other.Right) - Math.Max(seg.Left, other.Left));
                if (other.MatchedStrikes.Contains(seg) || otherOverlap >= 0.65 * other.Width)
                {
                    return true;
                }
            }

            return false;
        }

        bool IsSpanAllowed(int entryIdx, string spanText, double spanLeft, double spanRight, List<StrikeSegment> spanStrikes)
        {
            if (!AlphanumericRegex.IsMatch(spanText)) return false;

            double spanWidth = Math.Max(0.2, spanRight - spanLeft);
            if (spanStrikes.Count > 0)
            {
                // Require at least 65% width overlap with the strike segment
                double maxOverlap = spanStrikes.Max(seg =>
                    Math.Max(0.0, Math.Min(seg.Right, spanRight) - Math.Max(seg.Left, spanLeft)));
                if (maxOverlap < 0.65 * spanWidth)
                {
                    return false;
                }

                // Single-character / narrow-token (< 8pt) guard
                if (spanText.Length <= 1 || spanWidth < 8.0)
                {
                    bool allowed = spanStrikes.Any(seg => seg.IsAnnotation || HasContinuousLineCrossingAdjacentWord(entryIdx, seg));
                    if (!allowed) return false;
                }
            }

            return true;
        }

        var words = new List<WordBox>(rawEntries.Count);
        for (int i = 0; i < rawEntries.Count; i++)
        {
            var e = rawEntries[i];
            bool allStruck = e.Chars.All(c => c.IsStruck);
            bool noneStruck = e.Chars.All(c => !c.IsStruck);

            string formattedText;
            bool wordIsStruck;

            if (!e.HasAlphanumeric || noneStruck)
            {
                formattedText = e.PlainText;
                wordIsStruck = false;
            }
            else if (allStruck)
            {
                if (IsSpanAllowed(i, e.PlainText, e.Left, e.Right, e.MatchedStrikes))
                {
                    formattedText = e.PlainText;
                    wordIsStruck = true;
                }
                else
                {
                    formattedText = e.PlainText;
                    wordIsStruck = false;
                }
            }
            else
            {
                // Partial token: evaluate per delimiter-separated sub-token (e.g., 15-~~50~~)
                // so an unbroken alphanumeric word (like GATE) is never sliced mid-word when overlap < 65%,
                // while an unbroken word with >= 65% overlap (e.g. slight miss on first/last char) is cleanly struck.
                static bool IsSubTokenDelimiter(char ch) => ch is '-' or '–' or '—' or '/' or ':' or ',' or '(' or ')';

                var sb = new StringBuilder();
                int idx = 0;
                while (idx < e.Chars.Count)
                {
                    if (IsSubTokenDelimiter(e.Chars[idx].Character))
                    {
                        sb.Append(e.Chars[idx].Character);
                        idx++;
                        continue;
                    }

                    int subStart = idx;
                    while (idx < e.Chars.Count && !IsSubTokenDelimiter(e.Chars[idx].Character)) idx++;
                    var subChars = e.Chars.GetRange(subStart, idx - subStart);
                    string subText = new string(subChars.Select(c => c.Character).ToArray());
                    double subLeft = subChars.Min(c => c.Left);
                    double subRight = subChars.Max(c => c.Right);
                    var subStrikes = subChars
                        .Where(c => c.IsStruck && c.MatchedStrike != null)
                        .Select(c => c.MatchedStrike!)
                        .Distinct()
                        .ToList();

                    bool subAllStruck = subChars.All(c => c.IsStruck);
                    bool subAnyStruck = subChars.Any(c => c.IsStruck);

                    if (subAllStruck && IsSpanAllowed(i, subText, subLeft, subRight, subStrikes))
                    {
                        sb.Append("~~").Append(subText).Append("~~");
                    }
                    else if (subAnyStruck && subStrikes.Count > 0 && IsSpanAllowed(i, subText, subLeft, subRight, subStrikes))
                    {
                        sb.Append("~~").Append(subText).Append("~~");
                    }
                    else
                    {
                        sb.Append(subText);
                    }
                }

                formattedText = sb.ToString().Trim();
                if (formattedText == $"~~{e.PlainText}~~")
                {
                    formattedText = e.PlainText;
                    wordIsStruck = true;
                }
                else
                {
                    wordIsStruck = false;
                }
            }

            words.Add(new WordBox(
                e.Left,
                e.Right,
                e.Bottom,
                e.Top,
                e.Height,
                e.Width,
                formattedText,
                e.ColorHex,
                wordIsStruck));
        }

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
            var ordered = MergeTightGapTokens(line.OrderBy(w => w.Left).ToList());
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

    /// <summary>
    /// Merges adjacent WordBoxes on the same line when their horizontal gap is &lt; 0.35 * averageCharWidth
    /// (preventing split engineering codes like 'B01 N' -> 'B01N').
    /// </summary>
    private static List<WordBox> MergeTightGapTokens(List<WordBox> ordered)
    {
        if (ordered.Count <= 1) return ordered;

        var result = new List<WordBox>(ordered.Count) { ordered[0] };
        for (int i = 1; i < ordered.Count; i++)
        {
            var prev = result[^1];
            var curr = ordered[i];
            double gap = curr.Left - prev.Right;

            int prevPlainLen = Math.Max(1, prev.Text.Replace("~~", "").Length);
            int currPlainLen = Math.Max(1, curr.Text.Replace("~~", "").Length);
            double prevCharW = prev.Width / prevPlainLen;
            double currCharW = curr.Width / currPlainLen;
            double avgCharW = Math.Max(2.5, (prevCharW + currCharW) / 2.0);

            bool bothPlainOrBothStruck = prev.IsStruck == curr.IsStruck;
            bool isTightGap = gap >= -avgCharW * 0.4 && gap < 0.35 * avgCharW;
            bool isSplitEngCode = prev.Text.Replace("~~", "") is { Length: 3 } pClean &&
                                  curr.Text.Replace("~~", "") is { Length: 1 } cClean &&
                                  char.IsLetter(pClean[0]) && char.IsDigit(pClean[1]) && char.IsDigit(pClean[2]) &&
                                  char.IsLetter(cClean[0]) &&
                                  gap >= -1.0 && gap <= avgCharW * 1.6;

            if (bothPlainOrBothStruck && (isTightGap || isSplitEngCode))
            {
                string joinedText = $"{prev.Text}{curr.Text}";
                if (joinedText.Contains("~~~~")) joinedText = joinedText.Replace("~~~~", "");
                result[^1] = new WordBox(
                    Math.Min(prev.Left, curr.Left),
                    Math.Max(prev.Right, curr.Right),
                    Math.Min(prev.Bottom, curr.Bottom),
                    Math.Max(prev.Top, curr.Top),
                    Math.Max(prev.Height, curr.Height),
                    Math.Max(prev.Right, curr.Right) - Math.Min(prev.Left, curr.Left),
                    joinedText,
                    prev.ColorHex ?? curr.ColorHex,
                    prev.IsStruck);
            }
            else
            {
                result.Add(curr);
            }
        }
        return result;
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

        // 5. Fix split engineering codes (e.g. B01 N -> B01N, C01 N -> C01N, B11 N -> B11N)
        current = SplitEngCodeRegex.Replace(current, "$1$2");

        // 6. Strip any struck token that contains no alphanumeric characters (e.g. ~~-~~ -> -, ~~–~~ -> –, ~~...~~ -> ...)
        current = NonAlphanumericStruckRegex.Replace(current, m =>
            !AlphanumericRegex.IsMatch(m.Groups[1].Value) ? m.Groups[1].Value.Trim() : m.Value);

        // 6. Final safety check: if entire trimmed token has no alphanumeric characters, ensure no ~~ wrappers remain
        var trimmed = current.Trim();
        if (trimmed.Contains("~~") && !AlphanumericRegex.IsMatch(trimmed))
        {
            current = trimmed.Replace("~~", "");
        }

        return current.Trim();
    }

    /// <summary>
    /// Enforces the Row-Level Consistency Rule:
    /// If a row's Remarks column is 'Deleted', or its MESC code AND all populated DN cells are struck-through,
    /// or >=50% of alphanumeric cells are struck, consistently apply ~~...~~ to all alphanumeric cells in that row
    /// (including Item description)—while keeping placeholder dashes (-) plain.
    /// </summary>
    public static void ApplyRowLevelConsistency(List<List<string>> rows)
    {
        if (rows == null || rows.Count <= 1) return;

        int remarksCol = -1;
        int mescCol = -1;
        var dnCols = new List<int>();
        var header = rows[0];
        for (int c = 0; c < header.Count; c++)
        {
            var h = (header[c] ?? string.Empty).Trim();
            if (remarksCol < 0 && (h.Contains("Remarks", StringComparison.OrdinalIgnoreCase) ||
                                   h.Contains("Remark", StringComparison.OrdinalIgnoreCase)))
            {
                remarksCol = c;
            }
            if (mescCol < 0 && h.Contains("MESC", StringComparison.OrdinalIgnoreCase))
            {
                mescCol = c;
            }
            if (NumericDnHeaderRegex.IsMatch(h))
            {
                dnCols.Add(c);
            }
        }

        for (int r = 1; r < rows.Count; r++)
        {
            var row = rows[r];
            if (row == null || row.Count == 0) continue;

            bool remarksDeleted = remarksCol >= 0 && remarksCol < row.Count &&
                                  row[remarksCol].Contains("Deleted", StringComparison.OrdinalIgnoreCase);

            bool mescStruck = mescCol >= 0 && mescCol < row.Count && row[mescCol].Contains("~~");
            bool allPopulatedDnsStruck = false;
            if (dnCols.Count > 0)
            {
                var populatedDns = dnCols
                    .Where(c => c < row.Count && AlphanumericRegex.IsMatch(row[c]))
                    .ToList();
                allPopulatedDnsStruck = populatedDns.Count > 0 && populatedDns.All(c => row[c].Contains("~~"));
            }

            var alphaCells = row
                .Select((text, idx) => (text, idx))
                .Where(pair => pair.idx != remarksCol && AlphanumericRegex.IsMatch(pair.text))
                .ToList();

            int struckAlphaCount = alphaCells.Count(pair => pair.text.Contains("~~"));
            double struckRatio = alphaCells.Count > 0 ? (double)struckAlphaCount / alphaCells.Count : 0.0;

            bool isDeletedRow = remarksDeleted || (mescStruck && allPopulatedDnsStruck) || struckRatio >= 0.50;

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
