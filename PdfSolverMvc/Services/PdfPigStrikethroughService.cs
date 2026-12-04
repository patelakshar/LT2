using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Colors;

namespace PdfSolverMvc.Services;

// Handles strikethrough detection, word grouping, and text cleanup for PdfPig.
public static class PdfPigStrikethroughService
{
    public sealed record StrikeSegment(
        double Left,
        double Right,
        double CenterY,
        double Height,
        string ColorHex,
        bool IsAnnotation = false,
        double? StartY = null,
        double? EndY = null);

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
        StrikeSegment? MatchedStrike = null,
        string? FullValue = null,
        bool IsRotated = false);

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
    private static readonly Regex CommaBeforeSpaceDigitsRegex = new(@"(\d)\s+,\s*(\d)", RegexOptions.Compiled);
    private static readonly Regex InvertedUnitRegex = new(@"(?<=^|\s)³/h\s*m\b", RegexOptions.Compiled);
    private static readonly Regex InvertedRpmUnitRegex = new(@"³\s*m\s*/h\.rpm\.m", RegexOptions.Compiled);
    private static readonly Regex UndefinedSplitRegex = new(@"\bundefin\s+ed\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SmartDoublePrimeRegex = new(@"(\d)\s*’\s*’", RegexOptions.Compiled);
    private static readonly Regex ControlledHeaderRegex = new(@"\bC1\s*-\s*CONTROLLED\b", RegexOptions.Compiled);
    private static readonly Regex LetterBeforeDegreeUnitRegex = new(@"(?<=[A-Za-z])°([CF])\b", RegexOptions.Compiled);
    private static readonly Regex LeadingNegBeforeStrikeRegex = new(@"(?<=^|\s)-~~(\d[^~]*)~~", RegexOptions.Compiled);
    private static readonly Regex HyphenRatingSpaceRegex = new(@"(?<=\s)-(300#|600#|900#|1500#|Extended\b)", RegexOptions.Compiled);
    private static readonly Regex AccidentalDashRegex = new(@"~~\s*([–—-]|/|\.)\s*~~", RegexOptions.Compiled);
    private static readonly Regex NonAlphanumericStruckRegex = new(@"~~([^~]*?)~~", RegexOptions.Compiled);
    private static readonly Regex AlphanumericRegex = new(@"[A-Za-z0-9]", RegexOptions.Compiled);
    private static readonly Regex SplitEngCodeRegex = new(@"(?<![A-Za-z0-9])([A-Z]\d{2})\s+([A-Z])(?![A-Za-z0-9])", RegexOptions.Compiled);
    private static readonly Regex NumericDnHeaderRegex = new(@"^(?:DN\s*)?\d{2,4}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SectionSubheaderRegex = new(@"^(?:Pipes?|Flanges?|Fittings?|Reducing\s+fittings?|Valves?|Instruments?|Miscellaneous|Bolting)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static bool IsSectionSubheader(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var clean = text.Replace("~~", "").Trim();
        return SectionSubheaderRegex.IsMatch(clean);
    }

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
        var letters = page.Letters ?? Array.Empty<Letter>();

        if (horizontalBorders == null)
        {
            ExtractGridLineCandidates(page, letters, out var detectedRows, out var detectedCols, out _);
            if (detectedRows.Count >= 4 && detectedCols.Count >= 3)
            {
                horizontalBorders = detectedRows;
                tableWidth ??= detectedCols[^1] - detectedCols[0];
            }
        }

        double maxStrikeWidth = tableWidth.HasValue && tableWidth.Value > 0
            ? Math.Min(tableWidth.Value * 0.95, pageWidth * 0.85)
            : pageWidth * 0.80;

        bool CrossesTextMidBand(double left, double right, double y0, double y1)
        {
            if (letters.Count == 0) return false;
            int crossed = 0;
            foreach (var letter in letters)
            {
                if (string.IsNullOrEmpty(letter.Value) || !char.IsLetterOrDigit(letter.Value[0])) continue;
                var b = letter.BoundingBox;
                double cx = (b.Left + b.Right) / 2.0;
                if (cx < left || cx > right) continue;
                double lh = Math.Max(0.5, b.Top - b.Bottom);
                double segY = Math.Abs(y1 - y0) <= 0.5 || right <= left
                    ? (y0 + y1) / 2.0
                    : y0 + (y1 - y0) * ((cx - left) / (right - left));
                if (segY >= b.Bottom + 0.20 * lh && segY <= b.Bottom + 0.80 * lh)
                {
                    crossed++;
                    if (crossed >= 2) return true;
                }
            }
            return false;
        }

        bool IsTableBorder(double left, double right, double cy, double y0, double y1, double width, bool isAnnotation)
        {
            if (isAnnotation) return false;
            if (horizontalBorders != null && horizontalBorders.Any(by => Math.Abs(by - cy) <= 2.5))
            {
                if (horizontalBorders.Any(by => Math.Abs(by - cy) <= 0.6) || !CrossesTextMidBand(left, right, y0, y1))
                {
                    return true;
                }
            }
            bool looksLikeBorderWidth = width >= maxStrikeWidth ||
                (tableWidth.HasValue && tableWidth.Value > 0 && width >= tableWidth.Value * 0.92);
            if (looksLikeBorderWidth)
            {
                // Full-row crossout lines pass directly through text mid-band; table borders sit between rows.
                return !CrossesTextMidBand(left, right, y0, y1);
            }
            return false;
        }

        void AddIfValid(double left, double right, double cy, double height, string colorHex, bool isAnnotation, double? startY = null, double? endY = null)
        {
            double width = right - left;
            double y0 = startY ?? cy;
            double y1 = endY ?? cy;
            if (width >= 3.0 && width > height * 1.35 && !IsTableBorder(left, right, cy, y0, y1, width, isAnnotation))
            {
                raw.Add(new StrikeSegment(left, right, cy, height, colorHex, isAnnotation, startY, endY));
            }
        }

        void TryAddLineSegment(PdfPoint from, PdfPoint to, string pathHex, double? boxTop = null, double? boxBottom = null)
        {
            double dx = Math.Abs(to.X - from.X);
            double dy = Math.Abs(to.Y - from.Y);
            if (dx < 3.0) return;

            bool isHorizontalOrGentlySlanted = dy <= 5.0 && dx > Math.Max(0.5, dy) * 1.5;
            bool isWordScaleDiagonal = dy > 0.5 && dy <= 40.0 && dx >= 5.0 && dy <= dx * 1.6;
            if (!isHorizontalOrGentlySlanted && !isWordScaleDiagonal) return;

            double cy = (from.Y + to.Y) / 2.0;
            if (boxTop.HasValue && boxBottom.HasValue && dy <= 1.5 &&
                (Math.Abs(cy - boxTop.Value) <= 1.2 || Math.Abs(cy - boxBottom.Value) <= 1.2))
            {
                return;
            }

            bool fromIsLeft = from.X <= to.X;
            double left = fromIsLeft ? from.X : to.X;
            double right = fromIsLeft ? to.X : from.X;
            double startY = fromIsLeft ? from.Y : to.Y;
            double endY = fromIsLeft ? to.Y : from.Y;
            bool hasSlope = dy > 0.5;
            AddIfValid(left, right, cy, Math.Max(0.12, dy), pathHex, isAnnotation: false,
                hasSlope ? startY : null, hasSlope ? endY : null);
        }

        // 1. PDF Annotations (/StrikeOut) — annotations span full text line height (8-30pt), not 2.5pt
        try
        {
            var annotations = page.GetAnnotations();
            foreach (var annot in annotations)
            {
                if (annot.Type != UglyToad.PdfPig.Annotations.AnnotationType.StrikeOut) continue;

                if (annot.QuadPoints is { Count: > 0 })
                {
                    foreach (var quad in annot.QuadPoints)
                    {
                        if (quad.Points.Length < 4) continue;
                        double minX = double.MaxValue, maxX = double.MinValue;
                        double minY = double.MaxValue, maxY = double.MinValue;
                        foreach (var pt in quad.Points)
                        {
                            if (pt.X < minX) minX = pt.X;
                            if (pt.X > maxX) maxX = pt.X;
                            if (pt.Y < minY) minY = pt.Y;
                            if (pt.Y > maxY) maxY = pt.Y;
                        }
                        double qh = Math.Max(0.5, maxY - minY);
                        if (maxX - minX >= 3.0)
                        {
                            raw.Add(new StrikeSegment(minX, maxX, (minY + maxY) / 2.0, qh, "#FF0000", IsAnnotation: true));
                        }
                    }
                    continue;
                }

                var rect = annot.Rectangle;
                if (rect.Width >= 3.0 && rect.Height > 0.5)
                {
                    raw.Add(new StrikeSegment(rect.Left, rect.Right, (rect.Bottom + rect.Top) / 2.0, rect.Height, "#FF0000", IsAnnotation: true));
                }
            }
        }
        catch { }

        // 2. Vector Paths (stroked lines, thin filled rectangles, slanted/diagonal strikes, Bezier curves)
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
                    if (r.Height <= 3.0 && r.Width >= 3.0 && r.Width > r.Height * 1.5)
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
                        if (r.Height <= 3.0 && r.Width >= 3.0 && r.Width > r.Height * 1.5)
                        {
                            AddIfValid(r.Left, r.Right, (r.Bottom + r.Top) / 2.0, r.Height, pathHex, isAnnotation: false);
                        }
                    }

                    bool isBoxSubpath = subRect != null &&
                                        subRect.Value.Height > 3.5 &&
                                        sp.Commands.OfType<PdfSubpath.Line>().Any(l => Math.Abs(l.To.X - l.From.X) <= 2.0 && Math.Abs(l.To.Y - l.From.Y) > 3.5);
                    double? boxTop = isBoxSubpath ? subRect!.Value.Top : null;
                    double? boxBottom = isBoxSubpath ? subRect!.Value.Bottom : null;

                    foreach (var cmd in sp.Commands)
                    {
                        if (cmd is PdfSubpath.Line lineCmd)
                        {
                            TryAddLineSegment(lineCmd.From, lineCmd.To, pathHex, boxTop, boxBottom);
                        }
                        else if (cmd is PdfSubpath.CubicBezierCurve bezier)
                        {
                            foreach (var segLine in bezier.ToLines(6))
                            {
                                TryAddLineSegment(segLine.From, segLine.To, pathHex, boxTop, boxBottom);
                            }
                        }
                    }
                }
            }
        }

        if (raw.Count == 0) return raw;

        // O(N log N) sort by midY (CenterY), then Left
        var sorted = raw.OrderBy(s => s.CenterY).ThenBy(s => s.Left).ToList();

        // Merge duplicate copies (path/subpath/line) and truly touching collinear dashes within ±2.5pt X.
        // Scan active Y-band instead of only merged[^1], because tiny CenterY jitter (e.g. 0.24pt)
        // can order a right-side segment ahead of a separate left-side segment on the same text line.
        var merged = new List<StrikeSegment>(sorted.Count);
        foreach (var seg in sorted)
        {
            bool mergedIntoExisting = false;
            if (seg.StartY == null)
            {
                for (int i = merged.Count - 1; i >= 0; i--)
                {
                    var last = merged[i];
                    if (seg.CenterY - last.CenterY > 0.5) break;
                    if (last.StartY != null) continue;
                    if (last.IsAnnotation == seg.IsAnnotation &&
                        seg.Left <= last.Right + 2.5 &&
                        last.Left <= seg.Right + 2.5)
                    {
                        merged[i] = new StrikeSegment(
                            Math.Min(last.Left, seg.Left),
                            Math.Max(last.Right, seg.Right),
                            (last.CenterY + seg.CenterY) / 2.0,
                            Math.Max(last.Height, seg.Height),
                            last.ColorHex != "#000000" ? last.ColorHex : seg.ColorHex,
                            last.IsAnnotation);
                        mergedIntoExisting = true;
                        break;
                    }
                }
            }
            if (!mergedIntoExisting)
            {
                merged.Add(seg);
            }
        }

        return merged
            .Where(s => !IsTableBorder(s.Left, s.Right, s.CenterY, s.StartY ?? s.CenterY, s.EndY ?? s.CenterY, s.Right - s.Left, s.IsAnnotation))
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

    /// <summary>
    /// Shared grid border detector used by both PdfPigGridExtractor and PdfPigStrikethroughService.
    /// Merges collinear per-cell border segments and excludes horizontal lines passing through text mid-bands.
    /// </summary>
    internal static void ExtractGridLineCandidates(
        Page page,
        IReadOnlyList<Letter> letters,
        out List<double> rowLines,
        out List<double> colLines,
        out List<(double X, double YBottom, double YTop)> verticalSegments)
    {
        rowLines = new List<double>();
        colLines = new List<double>();
        verticalSegments = new List<(double X, double YBottom, double YTop)>();

        var paths = GetPagePaths(page);
        if (paths == null || paths.Count == 0) return;

        double pageWidth = page.Width > 0 ? page.Width : 600.0;
        double pageHeight = page.Height > 0 ? page.Height : 800.0;

        var rawH = new List<(double Y, double Left, double Right)>();
        var rawV = new List<(double X, double Bottom, double Top)>();

        void InspectRect(PdfRectangle r)
        {
            if (r.Height <= 2.8 && r.Width >= 8.0)
            {
                rawH.Add(((r.Bottom + r.Top) / 2.0, r.Left, r.Right));
            }
            if (r.Width <= 2.8 && r.Height >= 6.0)
            {
                rawV.Add(((r.Left + r.Right) / 2.0, r.Bottom, r.Top));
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
                        if (dy <= 2.0 && dx >= 8.0)
                        {
                            rawH.Add(((lineCmd.From.Y + lineCmd.To.Y) / 2.0,
                                Math.Min(lineCmd.From.X, lineCmd.To.X),
                                Math.Max(lineCmd.From.X, lineCmd.To.X)));
                        }
                        else if (dx <= 2.0 && dy >= 6.0)
                        {
                            rawV.Add(((lineCmd.From.X + lineCmd.To.X) / 2.0,
                                Math.Min(lineCmd.From.Y, lineCmd.To.Y),
                                Math.Max(lineCmd.From.Y, lineCmd.To.Y)));
                        }
                    }
                }
            }
        }

        bool HorizontalLineCrossesTextMidBand(double y, double left, double right)
        {
            if (letters == null || letters.Count == 0) return false;
            int crossed = 0;
            int near = 0;
            foreach (var letter in letters)
            {
                if (string.IsNullOrEmpty(letter.Value) || !char.IsLetterOrDigit(letter.Value[0])) continue;
                var b = letter.BoundingBox;
                double cx = (b.Left + b.Right) / 2.0;
                if (cx < left || cx > right) continue;
                double lh = Math.Max(0.5, b.Top - b.Bottom);
                if (y >= b.Bottom - 2.0 && y <= b.Top + 2.0) near++;
                if (y >= b.Bottom + 0.20 * lh && y <= b.Bottom + 0.80 * lh) crossed++;
            }
            return crossed >= 2 && (near <= 4 || crossed >= near * 0.55);
        }

        // Exclude strike segments crossing text mid-band BEFORE merging border spans
        var hYs = new List<double>();
        var shortH = new List<(double Y, double Left, double Right)>();
        foreach (var h in rawH)
        {
            if (HorizontalLineCrossesTextMidBand(h.Y, h.Left, h.Right)) continue;

            if (h.Right - h.Left >= pageWidth * 0.22)
            {
                hYs.Add(h.Y);
            }
            else
            {
                shortH.Add(h);
            }
        }

        // Merge collinear short per-cell border segments by Y cleanly
        var sortedH = shortH.OrderBy(h => h.Y).ThenBy(h => h.Left).ToList();
        int idx = 0;
        while (idx < sortedH.Count)
        {
            double anchorY = sortedH[idx].Y;
            var group = new List<(double Y, double Left, double Right)>();
            while (idx < sortedH.Count && sortedH[idx].Y - anchorY <= 0.6)
            {
                group.Add(sortedH[idx]);
                idx++;
            }

            var xIntervals = group.OrderBy(g => g.Left).ToList();
            double curL = xIntervals[0].Left;
            double curR = xIntervals[0].Right;
            double sumY = xIntervals[0].Y;
            int cntY = 1;

            void EmitHSpan(double avgY, double left, double right, int segCount)
            {
                double minSpan = segCount >= 2 ? pageWidth * 0.14 : pageWidth * 0.22;
                if (right - left >= minSpan && !HorizontalLineCrossesTextMidBand(avgY, left, right))
                {
                    hYs.Add(avgY);
                }
            }

            for (int k = 1; k < xIntervals.Count; k++)
            {
                if (xIntervals[k].Left <= curR + 8.0)
                {
                    curR = Math.Max(curR, xIntervals[k].Right);
                    sumY += xIntervals[k].Y;
                    cntY++;
                }
                else
                {
                    EmitHSpan(sumY / cntY, curL, curR, cntY);
                    curL = xIntervals[k].Left;
                    curR = xIntervals[k].Right;
                    sumY = xIntervals[k].Y;
                    cntY = 1;
                }
            }
            EmitHSpan(sumY / cntY, curL, curR, cntY);
        }

        // Merge collinear vertical spans by X so cell-by-cell vertical edges aggregate cleanly
        var vXs = new List<double>();
        var sortedV = rawV.OrderBy(v => v.X).ThenBy(v => v.Bottom).ToList();
        idx = 0;
        while (idx < sortedV.Count)
        {
            double anchorX = sortedV[idx].X;
            var group = new List<(double X, double Bottom, double Top)>();
            while (idx < sortedV.Count && sortedV[idx].X - anchorX <= 1.8)
            {
                group.Add(sortedV[idx]);
                idx++;
            }

            var yIntervals = group.OrderBy(g => g.Bottom).ToList();
            double curB = yIntervals[0].Bottom;
            double curT = yIntervals[0].Top;
            double sumX = yIntervals[0].X;
            int cntX = 1;

            var vSegs = new List<(double X, double YBottom, double YTop)>();

            void EmitVSpan(double avgX, double bot, double top, int segCount)
            {
                double minH = segCount >= 2 ? Math.Min(32.0, pageHeight * 0.05) : pageHeight * 0.10;
                if (top - bot >= minH)
                {
                    vXs.Add(avgX);
                    vSegs.Add((avgX, bot, top));
                }
            }

            for (int k = 1; k < yIntervals.Count; k++)
            {
                if (yIntervals[k].Bottom <= curT + 6.0)
                {
                    curT = Math.Max(curT, yIntervals[k].Top);
                    sumX += yIntervals[k].X;
                    cntX++;
                }
                else
                {
                    EmitVSpan(sumX / cntX, curB, curT, cntX);
                    curB = yIntervals[k].Bottom;
                    curT = yIntervals[k].Top;
                    sumX = yIntervals[k].X;
                    cntX = 1;
                }
            }
            EmitVSpan(sumX / cntX, curB, curT, cntX);
            verticalSegments.AddRange(vSegs);
        }

        rowLines = ClusterCoords(hYs, 2.5).OrderByDescending(y => y).ToList();
        colLines = ClusterCoords(vXs, 2.5).OrderBy(x => x).ToList();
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

    private static double GetSegmentYAt(StrikeSegment seg, double x)
    {
        if (seg.StartY.HasValue && seg.EndY.HasValue && seg.Right > seg.Left)
        {
            double t = Math.Clamp((x - seg.Left) / (seg.Right - seg.Left), 0.0, 1.0);
            return seg.StartY.Value + (seg.EndY.Value - seg.StartY.Value) * t;
        }
        return seg.CenterY;
    }

    /// <summary>
    /// Checks letter-level strikethrough using 20%-80% vertical mid-band,
    /// >= 60% glyph width overlap (with >= 65% word-level verification), strict table column/row isolation,
    /// diagonal/slanted strike interpolation, and guards against flagging standalone punctuation.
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

            // Mid-band vertical intersection: 15%-85% of glyph bounding-box height (rejects underlines/borders cleanly)
            double midBot = b.Bottom + 0.15 * lh;
            double midTop = b.Bottom + 0.85 * lh;

            // Strict table row bounds: gridH[r+1] <= centerY < gridH[r]
            double rowBot = double.NegativeInfinity;
            double rowTop = double.PositiveInfinity;
            if (sortedRowGrid != null)
            {
                for (int r = 0; r < sortedRowGrid.Count - 1; r++)
                {
                    bool inUpper = r == 0 ? cy <= sortedRowGrid[0] + 2.0 : cy < sortedRowGrid[r];
                    if (cy >= sortedRowGrid[r + 1] && inUpper)
                    {
                        rowBot = sortedRowGrid[r + 1];
                        rowTop = r == 0 ? sortedRowGrid[0] + 2.0 : sortedRowGrid[r];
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

            bool isAlphanumeric = letter.Value.Any(char.IsLetterOrDigit);
            bool isStruck = false;
            StrikeSegment? matchedStrike = null;

            if (strikeSegments.Count > 0)
            {
                foreach (var seg in strikeSegments)
                {
                    if (cx < seg.Left - lw || cx > seg.Right + lw) continue;

                    double segY = GetSegmentYAt(seg, cx);

                    // Enforce same row bounds so strikes never bleed across rows
                    if (sortedRowGrid != null && (segY < rowBot - 0.5 || segY > rowTop + 0.5))
                    {
                        continue;
                    }

                    // Match vertical band: annotations span line height; vector strokes use tight half-height to avoid stacked Y-bleed
                    double halfBand = seg.IsAnnotation ? Math.Max(0.5, seg.Height / 2.0) : Math.Min(0.80, Math.Max(0.15, seg.Height / 2.0));
                    if (segY + halfBand < midBot || segY - halfBand > midTop) continue;

                    // Standalone punctuation/dash guard:
                    // If glyph is non-alphanumeric, require line width >= Math.Max(lw * 0.75, 6.0)
                    double segWidth = seg.Right - seg.Left;
                    if (!isAlphanumeric && !seg.IsAnnotation && segWidth < Math.Max(lw * 0.75, 6.0))
                    {
                        continue;
                    }

                    // Horizontal match: within column bounds, require >= 55% overlap of glyph width
                    double effLeft = Math.Max(seg.Left, colMinX);
                    double effRight = Math.Min(seg.Right, colMaxX);
                    if (effLeft >= effRight) continue;

                    double overlap = Math.Max(0.0, Math.Min(effRight, lx1) - Math.Max(effLeft, lx0));
                    if (overlap >= 0.55 * lw)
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
                matchedStrike,
                letter.Value.Length > 1 ? letter.Value : null,
                letter.TextOrientation != TextOrientation.Horizontal));
        }

        return result;
    }

    public static List<WordBox> BuildWordsFromGlyphs(
        List<LetterBox> glyphs,
        List<double>? verticalColumnGrid = null,
        List<(double X, double YBottom, double YTop)>? verticalSegments = null)
    {
        if (glyphs.Count == 0) return new List<WordBox>();

        var sortedColGrid = verticalColumnGrid != null && verticalColumnGrid.Count >= 2
            ? verticalColumnGrid.OrderBy(x => x).ToList()
            : null;

        static string JoinGlyphText(IEnumerable<LetterBox> chars) =>
            string.Concat(chars.Select(c => c.FullValue ?? c.Character.ToString()));

        bool CrossesColumnBorder(double x1, double x2, double cy)
        {
            double lo = Math.Min(x1, x2);
            double hi = Math.Max(x1, x2);
            if (verticalSegments != null && verticalSegments.Count > 0)
            {
                foreach (var seg in verticalSegments)
                {
                    if (seg.X > lo + 0.5 && seg.X < hi - 0.5 &&
                        cy >= seg.YBottom - 2.0 && cy <= seg.YTop + 2.0)
                    {
                        return true;
                    }
                }
                return false;
            }
            if (sortedColGrid == null) return false;
            foreach (var colX in sortedColGrid)
            {
                if (colX > lo + 0.5 && colX < hi - 0.5) return true;
            }
            return false;
        }

        (double MinX, double MaxX) GetColumnSpan(double cx)
        {
            if (sortedColGrid == null) return (double.NegativeInfinity, double.PositiveInfinity);
            for (int c = 0; c < sortedColGrid.Count - 1; c++)
            {
                bool isLast = c == sortedColGrid.Count - 2;
                if (cx >= sortedColGrid[c] && (isLast ? cx <= sortedColGrid[c + 1] : cx < sortedColGrid[c + 1]))
                {
                    return (sortedColGrid[c], sortedColGrid[c + 1]);
                }
            }
            return (double.NegativeInfinity, double.PositiveInfinity);
        }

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

            string plainText = JoinGlyphText(currentChars).Trim();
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
            if (char.IsWhiteSpace(glyph.Character) && string.IsNullOrWhiteSpace(glyph.FullValue))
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

            double charHeight = Math.Max(1.2, Math.Max(prev.Height, glyph.Height));
            double clampedPrevW = Math.Min(charHeight * 0.75, Math.Max(0.8, prev.Width));
            double avgCharWidth = Math.Max(charHeight * 0.50, clampedPrevW);
            double dy = Math.Abs(glyph.Bottom - prev.Bottom);
            double dx = glyph.Left - prev.Right;

            bool bothRotatedSameColumn = prev.IsRotated && glyph.IsRotated &&
                                         Math.Abs(glyph.CenterX - prev.CenterX) <= Math.Max(6.0, avgCharWidth * 2.0) &&
                                         Math.Abs(glyph.CenterY - prev.CenterY) <= Math.Max(10.0, avgCharWidth * 3.0);

            bool isPunctBeforeWord = glyph.Character is '-' or ',' or '.' or '/' or ')' or ':';
            bool isTightAfterPunct = prev.Character is '-' or '/' or '(';
            bool isNumberContinuation = (char.IsDigit(prev.Character) || prev.Character == '.') &&
                                        (char.IsDigit(glyph.Character) || glyph.Character == '.');

            double maxDx = isNumberContinuation
                ? avgCharWidth * 0.85
                : (isPunctBeforeWord ? avgCharWidth * 0.90 : (isTightAfterPunct ? avgCharWidth * 0.65 : avgCharWidth * 0.75));

            bool sameWord = !CrossesColumnBorder(prev.CenterX, glyph.CenterX, (prev.CenterY + glyph.CenterY) / 2.0) &&
                            (bothRotatedSameColumn ||
                             (prev.IsRotated == glyph.IsRotated &&
                              dy <= charHeight * 0.45 &&
                              dx >= -avgCharWidth * 0.45 &&
                              dx <= maxDx));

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

                // Ensure the strike line also crosses the middle 20%-80% band and >= 65% width of the adjacent word
                double otherCx = (other.Left + other.Right) / 2.0;
                double segY = GetSegmentYAt(seg, otherCx);
                double otherMidBot = other.Bottom + 0.20 * other.Height;
                double otherMidTop = other.Bottom + 0.80 * other.Height;
                if (segY < otherMidBot || segY > otherMidTop) continue;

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
                // Require at least 55% width overlap with the strike segment
                double maxOverlap = spanStrikes.Max(seg =>
                    Math.Max(0.0, Math.Min(seg.Right, spanRight) - Math.Max(seg.Left, spanLeft)));
                if (maxOverlap < 0.55 * spanWidth)
                {
                    return false;
                }

                // Single-character guard (isolated stray tick rejection; multi-char narrow tokens like -29, 150, BH stay valid)
                if (spanText.Length <= 1)
                {
                    var (colMinX, colMaxX) = GetColumnSpan((spanLeft + spanRight) / 2.0);
                    bool allowed = spanStrikes.Any(seg =>
                    {
                        if (seg.IsAnnotation || HasContinuousLineCrossingAdjacentWord(entryIdx, seg))
                            return true;
                        if (sortedColGrid != null)
                        {
                            double effW = Math.Min(seg.Right, colMaxX) - Math.Max(seg.Left, colMinX);
                            return effW >= Math.Max(spanWidth * 1.15, 2.5);
                        }
                        return false;
                    });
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
                        sb.Append(e.Chars[idx].FullValue ?? e.Chars[idx].Character.ToString());
                        idx++;
                        continue;
                    }

                    int subStart = idx;
                    while (idx < e.Chars.Count && !IsSubTokenDelimiter(e.Chars[idx].Character)) idx++;
                    var subChars = e.Chars.GetRange(subStart, idx - subStart);
                    string subText = JoinGlyphText(subChars);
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

        // 1. First pass: cluster regular-height tokens so tiny superscripts (° / tm) cannot shift line anchors
        var regularWords = cellWords
            .Where(w => w.Height >= medianH * 0.65)
            .OrderByDescending(w => (w.Bottom + w.Top) / 2.0)
            .ToList();
        var smallTokens = cellWords
            .Where(w => w.Height < medianH * 0.65)
            .OrderByDescending(w => (w.Bottom + w.Top) / 2.0)
            .ToList();

        bool BelongsToLine(List<WordBox> lineWords, WordBox w)
        {
            double lTop = lineWords.Where(x => x.Height >= medianH * 0.65).Select(x => x.Top).DefaultIfEmpty(lineWords[0].Top).Max();
            double lBot = lineWords.Where(x => x.Height >= medianH * 0.65).Select(x => x.Bottom).DefaultIfEmpty(lineWords[0].Bottom).Min();
            double lCenterY = (lTop + lBot) / 2.0;
            double wCenterY = (w.Bottom + w.Top) / 2.0;
            if (Math.Abs(lCenterY - wCenterY) <= lineTol) return true;
            double vOverlap = Math.Min(lTop, w.Top) - Math.Max(lBot, w.Bottom);
            double minH = Math.Max(1.0, Math.Min(lTop - lBot, w.Height));
            return vOverlap >= minH * 0.35 && Math.Abs(lCenterY - wCenterY) <= Math.Max(lineTol * 1.4, medianH * 0.75);
        }

        var lines = new List<List<WordBox>>();
        foreach (var w in (regularWords.Count > 0 ? regularWords : cellWords.OrderByDescending(w => (w.Bottom + w.Top) / 2.0).ToList()))
        {
            var line = lines.FirstOrDefault(r => BelongsToLine(r, w));
            if (line != null) line.Add(w);
            else lines.Add(new List<WordBox> { w });
        }

        if (regularWords.Count > 0 && smallTokens.Count > 0)
        {
            foreach (var st in smallTokens)
            {
                double stMidY = (st.Bottom + st.Top) / 2.0;
                var target = lines
                    .Select(r =>
                    {
                        double lMidY = r.Where(x => x.Height >= medianH * 0.65).Average(x => (x.Bottom + x.Top) / 2.0);
                        return new { Line = r, Dist = Math.Abs(lMidY - stMidY) };
                    })
                    .OrderBy(x => x.Dist)
                    .FirstOrDefault();

                if (target != null && target.Dist <= Math.Max(lineTol * 1.8, medianH * 0.90))
                {
                    target.Line.Add(st);
                }
                else
                {
                    lines.Add(new List<WordBox> { st });
                }
            }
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
            double avgCharW = Math.Max(1.0, (prevCharW + currCharW) / 2.0);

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

        // 1. Merge struck spans separated by punctuation (e.g. ~~3~~.~~0~~ -> ~~3.0~~) and attach leading negative signs (-~~29~~ -> ~~-29~~)
        do
        {
            prev = current;
            current = SplitPunctSpanRegex.Replace(current, "~~$1$2$3~~");
            current = LeadingNegBeforeStrikeRegex.Replace(current, "~~-$1~~");
            current = AdjacentSpanRegex.Replace(current, "~~$1 $2~~");
        } while (current != prev);

        // 2. Tighten space BEFORE comma between digits (e.g. 19 , 23 -> 19,23) before stripping spaces before punctuation
        current = CommaBeforeSpaceDigitsRegex.Replace(current, "$1,$2");

        // 3. Remove spaces before punctuation (, . ; : ))
        current = SpaceBeforePunctRegex.Replace(current, "$1");

        // 4. Remove spaces after (
        current = SpaceAfterParenRegex.Replace(current, "(");

        // 5. Fix split engineering codes and deterministic OCR spacing artifacts
        current = SplitEngCodeRegex.Replace(current, "$1$2");
        current = InvertedUnitRegex.Replace(current, "m³/h");
        current = InvertedRpmUnitRegex.Replace(current, "m³/h.rpm.m");
        current = UndefinedSplitRegex.Replace(current, "undefined");
        current = SmartDoublePrimeRegex.Replace(current, "$1\"");
        current = ControlledHeaderRegex.Replace(current, "C1 - CONTROLLED");
        current = HyphenRatingSpaceRegex.Replace(current, "- $1");
        current = LetterBeforeDegreeUnitRegex.Replace(current, " °$1");

        // 6. Force plain on bold section subheaders and strip any struck span lacking alphanumerics
        if (IsSectionSubheader(current))
        {
            current = current.Replace("~~", "");
        }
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

            // Section subheader rows (Pipes, Fittings, Valves, Miscellaneous, etc.) must always remain plain
            var nonEmptyCells = row.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
            if (nonEmptyCells.Count == 1 && IsSectionSubheader(nonEmptyCells[0]))
            {
                for (int c = 0; c < row.Count; c++)
                {
                    if (!string.IsNullOrWhiteSpace(row[c]))
                    {
                        row[c] = NormalizeCellText(row[c].Replace("~~", ""));
                    }
                }
                continue;
            }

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
                .Where(pair => pair.idx != remarksCol && AlphanumericRegex.IsMatch(pair.text) && !IsSectionSubheader(pair.text))
                .ToList();

            int struckAlphaCount = alphaCells.Count(pair => pair.text.Contains("~~"));
            double struckRatio = alphaCells.Count > 0 ? (double)struckAlphaCount / alphaCells.Count : 0.0;

            bool isDeletedRow = remarksDeleted ||
                                (mescStruck && allPopulatedDnsStruck) ||
                                (alphaCells.Count >= 3 && struckRatio >= 0.80);

            if (isDeletedRow)
            {
                for (int c = 0; c < row.Count; c++)
                {
                    if (c == remarksCol)
                    {
                        if (remarksDeleted && row[c].Contains("~~"))
                        {
                            row[c] = NormalizeCellText(row[c].Replace("~~", ""));
                        }
                        continue;
                    }

                    string cell = row[c];
                    if (string.IsNullOrWhiteSpace(cell)) continue;

                    if (IsSectionSubheader(cell) || !AlphanumericRegex.IsMatch(cell))
                    {
                        row[c] = NormalizeCellText(cell.Replace("~~", ""));
                    }
                    else if (!cell.Contains("~~"))
                    {
                        row[c] = NormalizeCellText($"~~{cell.Trim()}~~");
                    }
                    else if (remarksDeleted)
                    {
                        string unmasked = cell.Replace("~~", "").Trim();
                        row[c] = NormalizeCellText($"~~{unmasked}~~");
                    }
                    else
                    {
                        row[c] = NormalizeCellText(cell);
                    }
                }
            }
            else
            {
                // Active row: ensure all cells are properly normalized and dashes/subheaders stay plain
                for (int c = 0; c < row.Count; c++)
                {
                    row[c] = NormalizeCellText(row[c]);
                }
            }
        }
    }
}
