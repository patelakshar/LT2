using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace PdfSolverMvc.Services;

/// <summary>
/// Deterministic segment-bounded extractor for 2-panel numbered engineering datasheets
/// (e.g. API 610 pump/compressor datasheets with sequential line numbers 1..N, mixed bordered sub-tables,
/// and dotted key-value rows). Never projects sub-table vertical borders globally across unrelated rows.
/// </summary>
public static class PdfDatasheetExtractor
{
    private sealed record VSeg(double X, double YBottom, double YTop);
    private sealed record HSeg(double Y, double XLeft, double XRight);
    private sealed record FieldCell(double Left, double Right, double Bottom, double Top, string Text);

    private static readonly Regex PureIntRegex = new(@"^\d{1,2}$", RegexOptions.Compiled);
    private static readonly Regex UpperBoundTagRegex = new(@"^(?:MAX|MIN|RPM)$", RegexOptions.Compiled);
    private static readonly Regex ClauseRefOnlyRegex = new(@"^(?:\(\d+(?:\.\d+)+(?:\.?[a-z])?\)\s*)+$", RegexOptions.Compiled);
    private static readonly Regex NumericValueRegex = new(@"^[+-]?\d+(?:[.,]\d+)?$", RegexOptions.Compiled);
    private static readonly Regex EngineeringUnitRegex = new(
        @"^(?:mm|cm|m|kW|MW|m³/h|m3/h|°C|°F|bar\.g|bar\.a|bar|kPa|MPa|cP|\(%\)|%|kg|rpm|RPM|V|Hz|\(KJ/kgK\)|KJ/kgK|mg/kg|ppm|m³/h\.rpm\.m|\(dBA\))$",
        RegexOptions.Compiled);

    public static bool TryExtractFormDatasheet(
        Page page,
        IReadOnlyList<Letter> letters,
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment> strikeSegments,
        out string alignedText,
        out List<List<string>> tableRows,
        out string? diagnostics)
    {
        alignedText = string.Empty;
        tableRows = new List<List<string>>();
        diagnostics = null;

        if (letters.Count < 40 || page.Width <= 0 || page.Height <= 0)
        {
            return false;
        }

        var (vSegs, hSegs, dashedHorizontalCount) = CollectMergedVerticalAndHorizontalSegments(page);
        var rowNumberAnchors = FindSequentialRowNumberAnchors(page, letters, out double numGutterRightX);
        if (rowNumberAnchors.Count < 12)
        {
            return false;
        }

        // Confirm vertical center panel split near middle of page [0.42W .. 0.65W] AND dotted/form/checkbox layout
        double totalAnchorSpan = rowNumberAnchors[0].Top - rowNumberAnchors[^1].Bottom;
        double centerCoverage = MeasureVerticalCoverageInRange(vSegs, page.Width * 0.42, page.Width * 0.65);
        int solidHorizontalCount = hSegs.Count(h => h.XRight - h.XLeft >= 18.0);
        int tinySquareCheckboxCount = CountTinyVectorCheckboxes(page);
        bool hasFormStructure = dashedHorizontalCount >= 10 ||
                                (solidHorizontalCount >= 25 && tinySquareCheckboxCount >= 8);
        if (totalAnchorSpan < page.Height * 0.35 || centerCoverage < totalAnchorSpan * 0.35 || !hasFormStructure)
        {
            return false;
        }

        // Build words WITHOUT fake full-page global vertical column borders; only active local V segments cut tokens
        var activeVTuples = vSegs.Select(v => (v.X, v.YBottom, v.YTop)).ToList();
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(letters, strikeSegments.ToList(), null, null);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs, null, activeVTuples);
        if (words.Count == 0)
        {
            return false;
        }

        // Remove extreme top/bottom running ISO/API/IHS boilerplate stamps outside the datasheet grid
        words = words.Where(w =>
        {
            var t = w.Text.Replace("~~", "").Trim();
            if (w.Bottom >= page.Height * 0.935 || w.Top <= page.Height * 0.065)
            {
                if (t is "ISO" or "API" or "Standard" or "610" or "/" or "13709" or "13709:2003(E)" or "Copyright" or "American" or "Petroleum" or "Institute" or "©" or "2003" or "—" or "All" or "rights" or "reserved" or "Provided" or "by" or "IHS" or "under" or "license" or "with")
                    return false;
                if ((w.Bottom >= page.Height * 0.935 || w.Top <= page.Height * 0.025 || w.Left >= page.Width * 0.12) &&
                    (PureIntRegex.IsMatch(t) || Regex.IsMatch(t, @"^\d{3}$")))
                    return false;
            }
            return true;
        }).ToList();

        // Convert tiny embedded raster & vector radio/checkbox icons (○ / ◎ / ● / ☐ / ☒) into inline Unicode symbols
        InjectTinyRasterCircleSymbols(page, words);
        InjectTinyVectorCircleSymbols(page, words);
        InjectTinyVectorCheckboxSymbols(page, words);

        double bodyTopY = rowNumberAnchors[0].Top + 3.5;
        double bodyBotY = rowNumberAnchors[^1].Bottom - 6.0;
        double noteGutterRightX = FindNoteGutterRightX(vSegs, numGutterRightX, bodyBotY, bodyTopY);
        bool hasSeparateNoteCol = noteGutterRightX > numGutterRightX + 8.0;
        double leftContentStartX = hasSeparateNoteCol ? noteGutterRightX : numGutterRightX;
        double revGutterLeftX = FindRightRevisionGutterX(vSegs, words, page.Width, bodyTopY);

        var headerWords = words.Where(w => (w.Bottom + w.Top) / 2.0 > bodyTopY && w.Bottom < page.Height * 0.992).ToList();
        var bodyWords = words.Where(w => (w.Bottom + w.Top) / 2.0 <= bodyTopY && (w.Bottom + w.Top) / 2.0 >= bodyBotY - 18.0 && w.Top > page.Height * 0.030).ToList();

        // Identify structural sub-table column groups strictly inside Left or Right panel (excluding gutter/center dividers)
        var leftSubTables = DetectSubTableBands(vSegs, bodyWords, isLeftPanel: true, page.Width, bodyTopY, leftContentStartX, revGutterLeftX);
        var rightSubTables = DetectSubTableBands(vSegs, bodyWords, isLeftPanel: false, page.Width, bodyTopY, leftContentStartX, revGutterLeftX);

        double headerDividerX = FindBestVerticalDividerAtY(vSegs, page.Width * 0.44, page.Width * 0.60, bodyTopY + 15.0)
                                ?? page.Width * 0.48;

        // Partition body words into visual lines anchored by row numbers 1..N (preserving duplicate/wrapped rows)
        var visualLines = ClusterWordsIntoVisualLines(bodyWords);
        var rowLineRecords = BuildBodyRowRecords(
            visualLines,
            rowNumberAnchors,
            numGutterRightX,
            revGutterLeftX,
            hSegs);

        // Determine compact uniform Left/Right panel slot capacities across the whole page before per-panel compaction
        int maxLeftSubCols = leftSubTables.Count > 0 ? leftSubTables.Max(st => st.EffectiveColCount) : 4;
        int leftSlotCount = Math.Max(8, 2 + maxLeftSubCols); // Label + sub-table + split value & unit columns
        int rightSlotCount = 6; // RightLabel + sub-cols + RightValue + RightUnit
        int noteOffset = hasSeparateNoteCol ? 1 : 0;
        int leftStartCol = 1 + noteOffset;
        int rightStartCol = leftStartCol + leftSlotCount;
        int totalCols = 1 + noteOffset + leftSlotCount + rightSlotCount + 1;

        var assembledRows = new List<List<string>>();

        // 1. Emit Top Header rows packing Left and Right header boxes cleanly side-by-side without interleaving
        var leftHeaderLines = ClusterWordsIntoVisualLines(
            headerWords.Where(w => (w.Left + w.Right) / 2.0 < headerDividerX).ToList());
        var rightHeaderLines = ClusterWordsIntoVisualLines(
            headerWords.Where(w => (w.Left + w.Right) / 2.0 >= headerDividerX && (w.Left + w.Right) / 2.0 < revGutterLeftX).ToList());
        var headerRevText = ExtractGutterText(headerWords, revGutterLeftX, page.Width);

        bool hasTopLeftLogo = page.GetImages().Any(img =>
            img.BoundingBox.Width >= 18.0 &&
            img.BoundingBox.Height >= 18.0 &&
            (img.BoundingBox.Left + img.BoundingBox.Right) / 2.0 < headerDividerX &&
            img.BoundingBox.Bottom > bodyTopY + 15.0);
        int leftHeaderStartRow = (hasTopLeftLogo && leftHeaderLines.Count > 0 && rightHeaderLines.Count >= leftHeaderLines.Count + 2)
            ? Math.Max(2, rightHeaderLines.Count - leftHeaderLines.Count - 1)
            : (hasTopLeftLogo && leftHeaderLines.Count > 0 && rightHeaderLines.Count > leftHeaderLines.Count ? 1 : 0);
        int headerRowCount = Math.Max(leftHeaderStartRow + leftHeaderLines.Count, rightHeaderLines.Count);

        for (int hr = 0; hr < headerRowCount; hr++)
        {
            var row = CreateEmptyRow(totalCols);
            int lIdx = hr - leftHeaderStartRow;
            if (lIdx >= 0 && lIdx < leftHeaderLines.Count)
            {
                var lLine = leftHeaderLines[lIdx];
                double lY = lLine.Average(w => (w.Bottom + w.Top) / 2.0);
                var leftFields = BuildFieldCells(lLine, vSegs, lY);
                PlaceKeyValueFieldsInSlots(row, startCol: leftStartCol, leftSlotCount, leftFields, leftContentStartX, headerDividerX, isLeftPanel: true, rightIsEmpty: false);
            }
            if (hr < rightHeaderLines.Count)
            {
                var rLine = rightHeaderLines[hr];
                double rY = rLine.Average(w => (w.Bottom + w.Top) / 2.0);
                var rightFields = BuildFieldCells(rLine, vSegs, rY);
                PlaceKeyValueFieldsInSlots(row, startCol: rightStartCol, rightSlotCount, rightFields, headerDividerX, revGutterLeftX, isLeftPanel: false, rightIsEmpty: false);
            }
            if (hr == 0 && !string.IsNullOrEmpty(headerRevText))
            {
                row[^1] = headerRevText;
            }
            if (row.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                assembledRows.Add(row);
            }
        }
        int bodyStartAssembledIdx = assembledRows.Count;

        // 2. Emit Body Rows 1..N (same row index & side-by-side placement as visual datasheet)
        var bodyRowYList = new List<double>();
        var bodyRowCenterXList = new List<double>();
        foreach (var rec in rowLineRecords)
        {
            var row = CreateEmptyRow(totalCols);
            row[0] = rec.RowNumberText;

            double centerX = FindActiveCenterDividerX(vSegs, rec.CenterY, page.Width, leftContentStartX);

            if (hasSeparateNoteCol)
            {
                var noteWords = rec.Words
                    .Where(w => !rec.RowNumWords.Contains(w) &&
                                (w.Left + w.Right) / 2.0 >= numGutterRightX - 1.0 &&
                                (w.Left + w.Right) / 2.0 < noteGutterRightX - 0.5)
                    .ToList();
                row[1] = ExtractGutterText(noteWords, numGutterRightX - 1.0, noteGutterRightX);
            }

            var contentWords = rec.Words
                .Where(w => !rec.RowNumWords.Contains(w) &&
                            !rec.RevWords.Contains(w) &&
                            (!hasSeparateNoteCol || (w.Left + w.Right) / 2.0 >= noteGutterRightX - 0.5))
                .ToList();

            var allFields = BuildFieldCells(contentWords, vSegs, rec.CenterY);
            var leftFields = new List<FieldCell>();
            var rightFields = new List<FieldCell>();
            foreach (var fc in allFields)
            {
                bool startsLeft = fc.Left < centerX - 3.0;
                bool mostlyRight = (fc.Left + fc.Right) / 2.0 > centerX + 5.0 && fc.Left >= centerX - 18.0 && leftFields.Count > 0;
                if (startsLeft && !mostlyRight)
                {
                    leftFields.Add(fc);
                }
                else
                {
                    rightFields.Add(fc);
                }
            }

            var activeLeftSub = leftSubTables.FirstOrDefault(st => rec.CenterY >= st.YBot - 2.5 && rec.CenterY <= st.YTop + 2.5);
            if (activeLeftSub != null)
            {
                PlaceSubTableFieldsInSlots(row, startCol: leftStartCol, leftSlotCount, leftFields, activeLeftSub, leftContentStartX, centerX);
            }
            else
            {
                PlaceKeyValueFieldsInSlots(row, startCol: leftStartCol, leftSlotCount, leftFields, leftContentStartX, centerX, isLeftPanel: true, rightIsEmpty: rightFields.Count == 0);
            }

            var activeRightSub = rightSubTables.FirstOrDefault(st => rec.CenterY >= st.YBot - 2.5 && rec.CenterY <= st.YTop + 2.5);
            if (activeRightSub != null)
            {
                PlaceSubTableFieldsInSlots(row, startCol: rightStartCol, rightSlotCount, rightFields, activeRightSub, centerX, revGutterLeftX);
            }
            else
            {
                PlaceKeyValueFieldsInSlots(row, startCol: rightStartCol, rightSlotCount, rightFields, centerX, revGutterLeftX, isLeftPanel: false, rightIsEmpty: false);
            }

            row[^1] = ExtractGutterText(rec.RevWords, revGutterLeftX, page.Width);
            assembledRows.Add(row);
            bodyRowYList.Add(rec.CenterY);
            bodyRowCenterXList.Add(centerX);
        }

        // Lift orphan Left/Right answers sitting one visual line lower inside 2-line vertically merged boxes
        // (e.g. Page 2 Row 30 Right "N/A" and Page 2 Row 47 Left "NO")
        for (int b = 0; b + 1 < rowLineRecords.Count; b++)
        {
            var curRow = assembledRows[bodyStartAssembledIdx + b];
            var nxtRow = assembledRows[bodyStartAssembledIdx + b + 1];
            double rCx = bodyRowCenterXList[b];

            TryLiftMergedRowValue(curRow, nxtRow, leftStartCol, leftSlotCount, leftContentStartX, rCx, hSegs, bodyRowYList[b], bodyRowYList[b + 1]);
            TryLiftMergedRowValue(curRow, nxtRow, rightStartCol, rightSlotCount, rCx, revGutterLeftX, hSegs, bodyRowYList[b], bodyRowYList[b + 1]);
        }

        if (assembledRows.Count == 0)
        {
            return false;
        }

        // Compact unused trailing columns inside Left Panel and Right Panel independently so center divider stays aligned
        tableRows = CompactLeftAndRightPanels(assembledRows, leftStartCol, leftSlotCount, rightSlotCount);
        foreach (var r in tableRows)
        {
            for (int c = 0; c < r.Count; c++)
            {
                if (!string.IsNullOrEmpty(r[c]))
                {
                    r[c] = PdfPigStrikethroughService.NormalizeCellText(r[c]);
                }
            }
        }

        var sb = new StringBuilder();
        foreach (var row in tableRows)
        {
            int lastNonEmpty = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
            if (lastNonEmpty < 0) continue;
            sb.AppendLine(string.Join(" | ", row.Take(lastNonEmpty + 1)));
        }

        alignedText = sb.ToString().Trim();
        diagnostics = $"2-Panel Form Datasheet ({rowNumberAnchors.Count} rows, {leftSlotCount}L + {rightSlotCount}R slots)";
        return !string.IsNullOrWhiteSpace(alignedText);
    }

    private sealed record RowAnchor(double CenterY, double Bottom, double Top, PdfPigStrikethroughService.WordBox Word, int Value);
    private sealed record SubTableBand(double YBot, double YTop, List<double> ColBounds, bool HasTrailingCol, int EffectiveColCount, int PreSubSlots);
    private sealed record BodyRowRecord(
        string RowNumberText,
        double CenterY,
        double LeftNoteXMax,
        List<PdfPigStrikethroughService.WordBox> Words,
        HashSet<PdfPigStrikethroughService.WordBox> RowNumWords,
        HashSet<PdfPigStrikethroughService.WordBox> RevWords);

    private static (List<VSeg> VSegs, List<HSeg> HSegs, int DashedHorizontalCount) CollectMergedVerticalAndHorizontalSegments(Page page)
    {
        int dashedHorizontalCount = 0;
        var rawV = new List<VSeg>();
        var rawH = new List<HSeg>();
        foreach (var path in PdfPigStrikethroughService.GetPagePaths(page) ?? Array.Empty<UglyToad.PdfPig.Graphics.PdfPath>())
        {
            bool dashed = path.LineDashPattern != null && path.LineDashPattern.Value.Array.Count > 0;
            foreach (var sp in path)
            {
                foreach (var cmd in sp.Commands)
                {
                    if (cmd is PdfSubpath.Line l)
                    {
                        double dx = Math.Abs(l.From.X - l.To.X);
                        double dy = Math.Abs(l.From.Y - l.To.Y);
                        if (dx <= 1.0 && dy >= 4.0)
                        {
                            rawV.Add(new VSeg((l.From.X + l.To.X) / 2.0, Math.Min(l.From.Y, l.To.Y), Math.Max(l.From.Y, l.To.Y)));
                        }
                        else if (dy <= 1.0 && dx >= 4.0)
                        {
                            rawH.Add(new HSeg((l.From.Y + l.To.Y) / 2.0, Math.Min(l.From.X, l.To.X), Math.Max(l.From.X, l.To.X)));
                            if (dashed && dx >= 8.0) dashedHorizontalCount++;
                        }
                    }
                }
            }
        }

        var merged = new List<VSeg>();
        foreach (var group in rawV.GroupBy(s => Math.Round(s.X * 2.0) / 2.0))
        {
            var ordered = group.OrderBy(s => s.YBottom).ToList();
            double y0 = ordered[0].YBottom;
            double y1 = ordered[0].YTop;
            double sumX = ordered[0].X;
            int count = 1;

            for (int i = 1; i < ordered.Count; i++)
            {
                if (ordered[i].YBottom <= y1 + 3.0)
                {
                    y1 = Math.Max(y1, ordered[i].YTop);
                    sumX += ordered[i].X;
                    count++;
                }
                else
                {
                    merged.Add(new VSeg(sumX / count, y0, y1));
                    y0 = ordered[i].YBottom;
                    y1 = ordered[i].YTop;
                    sumX = ordered[i].X;
                    count = 1;
                }
            }
            merged.Add(new VSeg(sumX / count, y0, y1));
        }

        return (merged, rawH, dashedHorizontalCount);
    }

    private static bool HasHorizontalBorderBetween(List<HSeg> hSegs, double xMin, double xMax, double yUpper, double yLower)
    {
        double y0 = Math.Min(yUpper, yLower) + 0.8;
        double y1 = Math.Max(yUpper, yLower) - 0.8;
        if (y1 <= y0) return false;
        return hSegs.Any(h =>
            h.Y >= y0 && h.Y <= y1 &&
            Math.Min(h.XRight, xMax) - Math.Max(h.XLeft, xMin) >= Math.Min(12.0, (xMax - xMin) * 0.35));
    }

    private static void InjectTinyRasterCircleSymbols(Page page, List<PdfPigStrikethroughService.WordBox> words)
    {
        foreach (var img in page.GetImages())
        {
            var b = img.BoundingBox;
            if (b.Width < 2.0 || b.Width > 16.0 || b.Height < 2.0 || b.Height > 16.0) continue;

            byte[]? raw = null;
            if (img.TryGetPng(out var png) && png is { Length: > 0 }) raw = png;
            else if (img.TryGetBytesAsMemory(out var mem) && !mem.IsEmpty) raw = mem.ToArray();
            if (raw == null || raw.Length == 0) continue;

            try
            {
                using var bmp = SKBitmap.Decode(raw);
                if (bmp == null || bmp.Width < 4 || bmp.Height < 4) continue;

                double cx = (bmp.Width - 1) / 2.0;
                double cy = (bmp.Height - 1) / 2.0;
                double rad = Math.Max(1.5, Math.Min(bmp.Width, bmp.Height) / 2.0);
                double centerSum = 0; int centerCnt = 0;
                int outerDark = 0, outerCnt = 0;
                bool qTL = false, qTR = false, qBL = false, qBR = false;

                for (int y = 0; y < bmp.Height; y++)
                {
                    for (int x = 0; x < bmp.Width; x++)
                    {
                        var px = bmp.GetPixel(x, y);
                        double lum = (0.299 * px.Red + 0.587 * px.Green + 0.114 * px.Blue);
                        double dist = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) / rad;
                        if (dist <= 0.30)
                        {
                            centerSum += lum;
                            centerCnt++;
                        }
                        else if (dist >= 0.55 && dist <= 1.20)
                        {
                            outerCnt++;
                            if (lum < 185)
                            {
                                outerDark++;
                                if (y < cy && x < cx) qTL = true;
                                if (y < cy && x >= cx) qTR = true;
                                if (y >= cy && x < cx) qBL = true;
                                if (y >= cy && x >= cx) qBR = true;
                            }
                        }
                    }
                }

                if (centerCnt == 0 || outerCnt == 0) continue;
                int quadHits = (qTL ? 1 : 0) + (qTR ? 1 : 0) + (qBL ? 1 : 0) + (qBR ? 1 : 0);
                if (quadHits < 3 || outerDark / (double)outerCnt < 0.15) continue;

                double centerLum = centerSum / centerCnt;
                string symbol = centerLum >= 185 ? "○" : "◎";
                words.Add(new PdfPigStrikethroughService.WordBox(b.Left, b.Right, b.Bottom, b.Top, b.Height, b.Width, symbol));
            }
            catch
            {
                // Skip undecodable raster stream
            }
        }
    }

    private static void InjectTinyVectorCircleSymbols(Page page, List<PdfPigStrikethroughService.WordBox> words)
    {
        var candidates = new List<(PdfRectangle Bounds, bool Filled)>();
        foreach (var path in PdfPigStrikethroughService.GetPagePaths(page) ?? Array.Empty<UglyToad.PdfPig.Graphics.PdfPath>())
        {
            foreach (var sp in path)
            {
                bool hasCurve = sp.Commands.Any(c => c is PdfSubpath.BezierCurve);
                int lineCount = sp.Commands.Count(c => c is PdfSubpath.Line);
                if (!hasCurve && lineCount < 6) continue;

                var rect = sp.GetBoundingRectangle();
                if (!rect.HasValue) continue;
                var b = rect.Value;
                if (b.Width < 3.5 || b.Width > 14.0 || b.Height < 3.5 || b.Height > 14.0) continue;
                if (Math.Abs(b.Width - b.Height) > 2.5) continue;

                candidates.Add((b, path.IsFilled));
            }
        }

        if (candidates.Count == 0) return;

        var consumed = new bool[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
        {
            if (consumed[i]) continue;
            var outer = candidates[i];
            double ox = (outer.Bounds.Left + outer.Bounds.Right) / 2.0;
            double oy = (outer.Bounds.Bottom + outer.Bounds.Top) / 2.0;

            bool alreadyHasSymbol = words.Any(w =>
                Math.Abs((w.Left + w.Right) / 2.0 - ox) <= 3.0 &&
                Math.Abs((w.Bottom + w.Top) / 2.0 - oy) <= 3.0);
            if (alreadyHasSymbol) continue;

            bool hasConcentricInner = false;
            for (int j = 0; j < candidates.Count; j++)
            {
                if (i == j || consumed[j]) continue;
                var inner = candidates[j];
                double ix = (inner.Bounds.Left + inner.Bounds.Right) / 2.0;
                double iy = (inner.Bounds.Bottom + inner.Bounds.Top) / 2.0;
                if (Math.Abs(ox - ix) <= 2.0 && Math.Abs(oy - iy) <= 2.0 &&
                    inner.Bounds.Width < outer.Bounds.Width * 0.72)
                {
                    hasConcentricInner = true;
                    consumed[j] = true;
                }
            }

            string symbol = hasConcentricInner ? "◎" : (outer.Filled ? "●" : "○");
            words.Add(new PdfPigStrikethroughService.WordBox(
                outer.Bounds.Left,
                outer.Bounds.Right,
                outer.Bounds.Bottom,
                outer.Bounds.Top,
                outer.Bounds.Height,
                outer.Bounds.Width,
                symbol));
        }
    }

    private static int CountTinyVectorCheckboxes(Page page)
    {
        int count = 0;
        foreach (var path in PdfPigStrikethroughService.GetPagePaths(page) ?? Array.Empty<UglyToad.PdfPig.Graphics.PdfPath>())
        {
            foreach (var sp in path)
            {
                if (sp.Commands.Any(c => c is PdfSubpath.BezierCurve)) continue;
                int lineCount = sp.Commands.Count(c => c is PdfSubpath.Line);
                if (lineCount < 3) continue;
                var rect = sp.GetBoundingRectangle();
                if (!rect.HasValue) continue;
                var b = rect.Value;
                if (b.Width >= 3.5 && b.Width <= 10.5 && b.Height >= 3.5 && b.Height <= 10.5 &&
                    Math.Abs(b.Width - b.Height) <= 1.8)
                {
                    count++;
                }
            }
        }
        return count;
    }

    public static void InjectTinyVectorCheckboxSymbols(Page page, List<PdfPigStrikethroughService.WordBox> words)
    {
        var candidates = new List<(PdfRectangle Bounds, bool IsFilled)>();
        var diagonalMarks = new List<(double Left, double Right, double Bottom, double Top)>();

        foreach (var path in PdfPigStrikethroughService.GetPagePaths(page) ?? Array.Empty<UglyToad.PdfPig.Graphics.PdfPath>())
        {
            foreach (var sp in path)
            {
                foreach (var cmd in sp.Commands)
                {
                    if (cmd is PdfSubpath.Line ln)
                    {
                        double dx = Math.Abs(ln.To.X - ln.From.X);
                        double dy = Math.Abs(ln.To.Y - ln.From.Y);
                        if (dx >= 1.8 && dx <= 12.0 && dy >= 1.8 && dy <= 12.0)
                        {
                            diagonalMarks.Add((
                                Math.Min(ln.From.X, ln.To.X),
                                Math.Max(ln.From.X, ln.To.X),
                                Math.Min(ln.From.Y, ln.To.Y),
                                Math.Max(ln.From.Y, ln.To.Y)));
                        }
                    }
                }

                if (sp.Commands.Any(c => c is PdfSubpath.BezierCurve)) continue;
                int lineCount = sp.Commands.Count(c => c is PdfSubpath.Line);
                if (lineCount < 3) continue;

                var rect = sp.GetBoundingRectangle();
                if (!rect.HasValue) continue;
                var b = rect.Value;
                if (b.Width < 3.5 || b.Width > 10.5 || b.Height < 3.5 || b.Height > 10.5) continue;
                if (Math.Abs(b.Width - b.Height) > 1.8) continue;

                candidates.Add((b, path.IsFilled));
            }
        }

        if (candidates.Count == 0) return;

        foreach (var (b, isFilled) in candidates)
        {
            double cx = (b.Left + b.Right) / 2.0;
            double cy = (b.Bottom + b.Top) / 2.0;

            bool hasDiagonalInside = diagonalMarks.Any(d =>
                d.Right >= b.Left - 0.5 && d.Left <= b.Right + 0.5 &&
                d.Top >= b.Bottom - 0.5 && d.Bottom <= b.Top + 0.5);

            // Check if an existing word is an 'X'/'x'/'✓' checkmark inside this box or already a checkbox/radio symbol
            int existingIdx = words.FindIndex(w =>
                Math.Abs((w.Left + w.Right) / 2.0 - cx) <= b.Width * 0.75 &&
                Math.Abs((w.Bottom + w.Top) / 2.0 - cy) <= b.Height * 0.75);

            if (existingIdx >= 0)
            {
                var wText = words[existingIdx].Text.Replace("~~", "").Trim();
                if (wText is "☐" or "☒" or "☑" or "○" or "◎" or "●") continue;
                if (wText is "X" or "x" or "✓" or "✔")
                {
                    words[existingIdx] = new PdfPigStrikethroughService.WordBox(b.Left, b.Right, b.Bottom, b.Top, b.Height, b.Width, "☒");
                }
                continue;
            }

            string symbol = (isFilled || hasDiagonalInside) ? "☒" : "☐";
            words.Add(new PdfPigStrikethroughService.WordBox(b.Left, b.Right, b.Bottom, b.Top, b.Height, b.Width, symbol));
        }
    }

    private static List<RowAnchor> FindSequentialRowNumberAnchors(
        Page page,
        IReadOnlyList<Letter> letters,
        out double numGutterRightX)
    {
        numGutterRightX = page.Width * 0.095;
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(letters, new List<PdfPigStrikethroughService.StrikeSegment>(), null, null);
        var simpleWords = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        var candidates = simpleWords
            .Where(w => w.Left >= page.Width * 0.04 && w.Right <= page.Width * 0.185 &&
                        w.Bottom >= page.Height * 0.030 && w.Top <= page.Height * 0.92 &&
                        w.Height >= 2.5 && w.Height <= 10.0)
            .Select(w => new { Word = w, Clean = w.Text.Replace("~~", "").Trim() })
            .Where(x => PureIntRegex.IsMatch(x.Clean))
            .Select(x => new RowAnchor((x.Word.Bottom + x.Word.Top) / 2.0, x.Word.Bottom, x.Word.Top, x.Word, int.Parse(x.Clean)))
            .Where(a => a.Value >= 1 && a.Value <= 80)
            .OrderByDescending(a => a.CenterY)
            .ToList();

        if (candidates.Count < 12) return new List<RowAnchor>();

        // Keep longest column-aligned vertical strip around median Left/Right
        double medLeft = candidates.OrderBy(a => a.Word.Left).ElementAt(candidates.Count / 2).Word.Left;
        var aligned = candidates
            .Where(a => Math.Abs(a.Word.Left - medLeft) <= 8.0)
            .ToList();

        // Filter out outliers (only retain monotonically non-decreasing sequences like 1, 2, 3...50, 50...63)
        var seq = new List<RowAnchor>();
        int lastVal = 0;
        foreach (var a in aligned)
        {
            if (a.Value >= lastVal && a.Value <= lastVal + 3)
            {
                seq.Add(a);
                lastVal = a.Value;
            }
        }

        if (seq.Count >= 12)
        {
            numGutterRightX = seq.Max(a => a.Word.Right) + 1.5;
        }
        return seq;
    }

    private static double MeasureVerticalCoverageInRange(List<VSeg> vSegs, double xMin, double xMax)
    {
        var intervals = vSegs
            .Where(v => v.X >= xMin && v.X <= xMax && v.YTop - v.YBottom >= 15.0)
            .OrderBy(v => v.YBottom)
            .ToList();
        if (intervals.Count == 0) return 0;

        double total = 0;
        double cur0 = intervals[0].YBottom;
        double cur1 = intervals[0].YTop;
        foreach (var seg in intervals.Skip(1))
        {
            if (seg.YBottom <= cur1 + 4.0)
            {
                cur1 = Math.Max(cur1, seg.YTop);
            }
            else
            {
                total += cur1 - cur0;
                cur0 = seg.YBottom;
                cur1 = seg.YTop;
            }
        }
        total += cur1 - cur0;
        return total;
    }

    private static double FindRightRevisionGutterX(
        List<VSeg> vSegs,
        List<PdfPigStrikethroughService.WordBox> words,
        double pageWidth,
        double bodyTopY)
    {
        var revBorder = vSegs
            .Where(v => v.X >= pageWidth * 0.85 && v.X <= pageWidth * 0.92 && v.YTop - v.YBottom >= 40.0)
            .GroupBy(v => Math.Round(v.X / 3.0) * 3.0)
            .OrderByDescending(g => g.Sum(s => s.YTop - s.YBottom))
            .ThenBy(g => g.Key)
            .FirstOrDefault()
            ?? vSegs
            .Where(v => v.X >= pageWidth * 0.85 && v.X <= pageWidth * 0.94 && v.YTop - v.YBottom >= 40.0)
            .GroupBy(v => Math.Round(v.X / 3.0) * 3.0)
            .OrderByDescending(g => g.Sum(s => s.YTop - s.YBottom))
            .ThenBy(g => g.Key)
            .FirstOrDefault();
        if (revBorder != null)
        {
            return revBorder.Average(s => s.X);
        }

        var revWord = words.FirstOrDefault(w =>
            w.Left >= pageWidth * 0.85 &&
            (w.Text.Equals("Rev", StringComparison.OrdinalIgnoreCase) || w.Text.StartsWith("Revision", StringComparison.OrdinalIgnoreCase)) &&
            w.Bottom <= bodyTopY + 60.0);
        return revWord != null ? revWord.Left - 2.0 : pageWidth * 0.90;
    }

    private static double? FindBestVerticalDividerAtY(List<VSeg> vSegs, double xMin, double xMax, double y)
    {
        var match = vSegs
            .Where(v => v.X >= xMin && v.X <= xMax && v.YBottom - 2.0 <= y && v.YTop + 2.0 >= y && v.YTop - v.YBottom >= 15.0)
            .OrderByDescending(v => v.YTop - v.YBottom)
            .FirstOrDefault();
        return match?.X;
    }

    private static double FindActiveCenterDividerX(List<VSeg> vSegs, double rowY, double pageWidth, double leftNoteXMax)
    {
        // Exclude interior sub-table grid borders below 0.495W (like X=287.4 inside OPERATING) and pick the tallest continuous panel divider.
        var spanning = vSegs
            .Where(v => v.X >= pageWidth * 0.495 && v.X <= pageWidth * 0.64 &&
                        v.YBottom - 2.5 <= rowY && v.YTop + 2.5 >= rowY &&
                        v.YTop - v.YBottom >= 12.0)
            .ToList();

        if (spanning.Count > 0)
        {
            return spanning.OrderByDescending(v => v.YTop - v.YBottom).ThenByDescending(v => v.X).First().X;
        }

        return pageWidth * 0.504;
    }

    private static double FindNoteGutterRightX(
        List<VSeg> vSegs,
        double numGutterRightX,
        double bodyBotY,
        double bodyTopY)
    {
        double bodySpan = Math.Max(40.0, bodyTopY - bodyBotY);
        var match = vSegs
            .Where(v => v.X >= numGutterRightX + 10.0 && v.X <= numGutterRightX + 28.0 &&
                        (v.YTop - v.YBottom) >= bodySpan * 0.40)
            .OrderByDescending(v => v.YTop - v.YBottom)
            .FirstOrDefault();
        return match != null ? match.X : numGutterRightX;
    }

    private static List<SubTableBand> DetectSubTableBands(
        List<VSeg> vSegs,
        List<PdfPigStrikethroughService.WordBox> bodyWords,
        bool isLeftPanel,
        double pageWidth,
        double bodyTopY,
        double leftContentStartX,
        double revGutterLeftX)
    {
        // Collect strictly interior vertical segments within either Left or Right panel (never outer panel/gutter dividers)
        var interior = vSegs
            .Where(v =>
            {
                if (v.YTop - v.YBottom < 18.0 || v.YBottom > bodyTopY - 5.0) return false;
                double midY = (v.YBottom + Math.Min(v.YTop, bodyTopY)) / 2.0;
                double cDiv = FindActiveCenterDividerX(vSegs, midY, pageWidth, leftContentStartX);
                return isLeftPanel
                    ? v.X > leftContentStartX + 4.0 && v.X < cDiv - 4.0
                    : v.X > cDiv + 4.0 && v.X < revGutterLeftX - 4.0;
            })
            .OrderByDescending(v => v.YTop)
            .ToList();
        if (interior.Count < 2) return new List<SubTableBand>();

        var bands = new List<SubTableBand>();
        var used = new bool[interior.Count];
        for (int i = 0; i < interior.Count; i++)
        {
            if (used[i]) continue;
            var seed = interior[i];
            var group = new List<VSeg> { seed };
            used[i] = true;

            for (int j = 0; j < interior.Count; j++)
            {
                if (used[j]) continue;
                var cand = interior[j];
                double vOverlap = Math.Min(seed.YTop, cand.YTop) - Math.Max(seed.YBottom, cand.YBottom);
                double minH = Math.Min(seed.YTop - seed.YBottom, cand.YTop - cand.YBottom);
                if (vOverlap >= minH * 0.60 && Math.Abs(seed.YBottom - cand.YBottom) <= 8.0)
                {
                    group.Add(cand);
                    used[j] = true;
                }
            }

            var cols = group.Select(s => s.X).OrderBy(x => x).ToList();
            var uniqueCols = new List<double> { cols[0] };
            for (int k = 1; k < cols.Count; k++)
            {
                if (cols[k] - uniqueCols[^1] > 8.0) uniqueCols.Add(cols[k]);
            }
            if (uniqueCols.Count < 2) continue;

            double y0 = group.Min(s => s.YBottom);
            double y1 = group.Max(s => s.YTop);
            double bandMidY = (y0 + y1) / 2.0;
            double bandLeft = isLeftPanel
                ? leftContentStartX
                : FindActiveCenterDividerX(vSegs, bandMidY, pageWidth, leftContentStartX);
            double bandRight = isLeftPanel
                ? FindActiveCenterDividerX(vSegs, bandMidY, pageWidth, leftContentStartX)
                : revGutterLeftX;

            double lastB = uniqueCols[^1];
            bool hasTrailingCol = bandRight - lastB >= 18.0 &&
                                  bodyWords.Any(w =>
                                  {
                                      double wy = (w.Bottom + w.Top) / 2.0;
                                      return wy >= y0 - 2.5 && wy <= y1 + 2.5 &&
                                             w.Left >= lastB - 1.5 && w.Right <= bandRight + 1.5;
                                  });

            int preSubSlots = 1;
            var preWords = bodyWords
                .Where(w =>
                {
                    double wy = (w.Bottom + w.Top) / 2.0;
                    return wy >= y0 - 2.5 && wy <= y1 + 2.5 &&
                           w.Left >= bandLeft - 2.0 && w.Right < uniqueCols[0] - 2.0;
                })
                .ToList();
            if (preWords.Count > 1)
            {
                foreach (var line in ClusterWordsIntoVisualLines(preWords))
                {
                    int clusters = BuildFieldCells(line, vSegs, line.Average(w => (w.Bottom + w.Top) / 2.0)).Count;
                    if (clusters > preSubSlots) preSubSlots = Math.Min(3, clusters);
                }
            }

            int effectiveCols = (uniqueCols.Count - 1) + (hasTrailingCol ? 1 : 0);
            bands.Add(new SubTableBand(y0, y1, uniqueCols, hasTrailingCol, effectiveCols, preSubSlots));
        }
        return bands;
    }

    private static List<List<PdfPigStrikethroughService.WordBox>> ClusterWordsIntoVisualLines(List<PdfPigStrikethroughService.WordBox> words)
    {
        var lines = new List<List<PdfPigStrikethroughService.WordBox>>();
        if (words.Count == 0) return lines;

        // Place normal-height words first so small superscripts (°) or punctuation cannot split lines
        double medH = words.Select(w => w.Height).Where(h => h > 0).OrderBy(h => h).DefaultIfEmpty(4.5).ElementAt(words.Count / 2);
        var ordered = words
            .OrderByDescending(w => w.Height >= medH * 0.65 ? 1 : 0)
            .ThenByDescending(w => (w.Bottom + w.Top) / 2.0)
            .ToList();

        foreach (var w in ordered)
        {
            double wy = (w.Bottom + w.Top) / 2.0;
            List<PdfPigStrikethroughService.WordBox>? match = null;
            double bestDist = double.MaxValue;

            foreach (var ln in lines)
            {
                double lTop = ln.Max(x => x.Top);
                double lBot = ln.Min(x => x.Bottom);
                double ly = (lTop + lBot) / 2.0;
                double d = Math.Abs(ly - wy);
                double vOverlap = Math.Min(lTop, w.Top) - Math.Max(lBot, w.Bottom);
                double minH = Math.Max(1.0, Math.Min(lTop - lBot, w.Height));
                if ((d <= 3.0 || (vOverlap >= minH * 0.45 && d <= 4.5)) && d < bestDist)
                {
                    bestDist = d;
                    match = ln;
                }
            }

            if (match != null)
            {
                match.Add(w);
            }
            else
            {
                lines.Add(new List<PdfPigStrikethroughService.WordBox> { w });
            }
        }

        return lines
            .OrderByDescending(ln => ln.Average(w => (w.Bottom + w.Top) / 2.0))
            .Select(ln => ln.OrderBy(w => w.Left).ToList())
            .ToList();
    }

    private static List<BodyRowRecord> BuildBodyRowRecords(
        List<List<PdfPigStrikethroughService.WordBox>> visualLines,
        List<RowAnchor> rowAnchors,
        double numGutterRightX,
        double revGutterLeftX,
        List<HSeg> hSegs)
    {
        var anchorSet = rowAnchors.Select(a => a.Word).ToHashSet();
        var records = new List<BodyRowRecord>();

        for (int li = 0; li < visualLines.Count; li++)
        {
            var line = visualLines[li];
            double ly = line.Average(w => (w.Bottom + w.Top) / 2.0);
            var rowNumWords = line.Where(w => anchorSet.Contains(w) || (w.Left < numGutterRightX && PureIntRegex.IsMatch(w.Text.Trim()))).ToHashSet();
            var revWords = line.Where(w => (w.Left + w.Right) / 2.0 >= revGutterLeftX).ToHashSet();

            // Check if this unnumbered line is a wrapped fragment belonging to previous row OR an un-divided box continuation onto next numbered row (e.g. "Max & min" above "values refer")
            if (rowNumWords.Count == 0)
            {
                var remaining = new List<PdfPigStrikethroughService.WordBox>(line);

                if (records.Count > 0)
                {
                    var prev = records[^1];
                    double dyPrev = prev.CenterY - ly;
                    if (dyPrev > 0 && dyPrev <= 14.0)
                    {
                        var absorbed = new List<PdfPigStrikethroughService.WordBox>();
                        foreach (var w in remaining)
                        {
                            if (revWords.Contains(w))
                            {
                                prev.RevWords.Add(w);
                                absorbed.Add(w);
                                continue;
                            }

                            bool hasPrevWordAtSameX = prev.Words.Any(pw =>
                                !prev.RowNumWords.Contains(pw) &&
                                Math.Abs(pw.Left - w.Left) <= 22.0);
                            if (hasPrevWordAtSameX && !HasHorizontalBorderBetween(hSegs, w.Left, w.Right, prev.CenterY, ly))
                            {
                                prev.Words.Add(w);
                                absorbed.Add(w);
                            }
                        }
                        foreach (var w in absorbed) remaining.Remove(w);
                    }
                }

                if (remaining.Count > 0 && li + 1 < visualLines.Count)
                {
                    var nextLine = visualLines[li + 1];
                    double nextLy = nextLine.Average(w => (w.Bottom + w.Top) / 2.0);
                    double dyNext = ly - nextLy;
                    bool nextHasAnchor = nextLine.Any(nw => anchorSet.Contains(nw) || (nw.Left < numGutterRightX && PureIntRegex.IsMatch(nw.Text.Trim())));
                    if (nextHasAnchor && dyNext > 0 && dyNext <= 14.0)
                    {
                        var absorbedDown = new List<PdfPigStrikethroughService.WordBox>();
                        foreach (var w in remaining)
                        {
                            if (revWords.Contains(w)) continue;
                            bool hasNextWordAtSameX = nextLine.Any(nw =>
                                !anchorSet.Contains(nw) &&
                                Math.Abs(nw.Left - w.Left) <= 22.0);
                            if (hasNextWordAtSameX && !HasHorizontalBorderBetween(hSegs, w.Left, w.Right, ly, nextLy))
                            {
                                nextLine.Add(w);
                                absorbedDown.Add(w);
                            }
                        }
                        foreach (var w in absorbedDown) remaining.Remove(w);
                    }
                }

                if (remaining.Count == 0) continue;
                line = remaining;
                revWords = line.Where(w => (w.Left + w.Right) / 2.0 >= revGutterLeftX).ToHashSet();
            }

            string rowNumText = rowNumWords.Count > 0
                ? string.Join(" ", rowNumWords.OrderBy(w => w.Left).Select(w => w.Text.Replace("~~", "").Trim()))
                : string.Empty;

            records.Add(new BodyRowRecord(
                rowNumText,
                ly,
                numGutterRightX + 18.0,
                new List<PdfPigStrikethroughService.WordBox>(line),
                rowNumWords,
                revWords));
        }

        return records;
    }

    private static List<FieldCell> BuildFieldCells(
        List<PdfPigStrikethroughService.WordBox> sideWords,
        List<VSeg> vSegs,
        double rowY)
    {
        var cells = new List<FieldCell>();
        if (sideWords.Count == 0) return cells;

        var ordered = sideWords.OrderBy(w => w.Left).ToList();
        var current = new List<PdfPigStrikethroughService.WordBox> { ordered[0] };

        void Flush()
        {
            if (current.Count == 0) return;
            var txt = PdfPigStrikethroughService.FormatCellWords(current);
            if (!string.IsNullOrWhiteSpace(txt))
            {
                cells.Add(new FieldCell(
                    current.Min(w => w.Left),
                    current.Max(w => w.Right),
                    current.Min(w => w.Bottom),
                    current.Max(w => w.Top),
                    txt));
            }
            current.Clear();
        }

        // Order top-to-bottom within wrapped multi-line boxes ONLY inside the same field; keep Left->Right field cuts on anchor top line
        for (int i = 1; i < ordered.Count; i++)
        {
            var prev = ordered[i - 1];
            var curr = ordered[i];
            double gap = curr.Left - prev.Right;
            bool sameVisualBand = Math.Abs(((prev.Bottom + prev.Top) / 2.0) - ((curr.Bottom + curr.Top) / 2.0)) <= 4.5;

            bool borderBetween = vSegs.Any(v =>
                v.X > prev.Right - 0.5 && v.X < curr.Left + 0.5 &&
                v.YBottom - 2.0 <= rowY && v.YTop + 2.0 >= rowY);

            string pClean = prev.Text.Replace("~~", "").Trim();
            string cClean = curr.Text.Replace("~~", "").Trim();
            bool isValueBeforeCapTag = gap >= 3.5 &&
                                       Regex.IsMatch(pClean, @"\d$") &&
                                       UpperBoundTagRegex.IsMatch(cClean);
            bool prevJoinedTightToOperator = i >= 2 &&
                                             gap <= 6.5 &&
                                             (ordered[i - 1].Left - ordered[i - 2].Right) <= 5.0 &&
                                             ordered[i - 2].Text.Replace("~~", "").Trim() is "<" or ">" or "<=" or ">=" or "&";
            int afterUnitIdx = cClean == "°" && i + 1 < ordered.Count ? i + 2 : i + 1;
            bool followedByClauseRef = afterUnitIdx < ordered.Count &&
                                       ClauseRefOnlyRegex.IsMatch(ordered[afterUnitIdx].Text.Replace("~~", "").Trim());
            bool isNumberBeforeUnit = !prevJoinedTightToOperator &&
                                      !followedByClauseRef &&
                                      NumericValueRegex.IsMatch(pClean) &&
                                      (EngineeringUnitRegex.IsMatch(cClean) ||
                                       (cClean == "°" && i + 1 < ordered.Count && ordered[i + 1].Text.Replace("~~", "").Trim() is "C" or "F"));
            bool isCapLabelBeforeLowerVal = gap >= 4.5 &&
                                            pClean.Length >= 3 && pClean.All(ch => char.IsUpper(ch) || ch == ':') &&
                                            cClean.Length >= 3 && char.IsLower(cClean[0]) &&
                                            cClean != "to" && cClean != "or" && cClean != "bar.g" && cClean != "m³/h";
            bool keepTightUnitWithWord = (!NumericValueRegex.IsMatch(pClean) &&
                                          (cClean == "°C" || cClean == "°F") &&
                                          pClean.Any(char.IsLetter) &&
                                          (gap <= 9.2 || (pClean.Equals("TEMP", StringComparison.Ordinal) && gap <= 22.0))) ||
                                         (pClean == "bar.g" && cClean == "@" && gap <= 8.0) ||
                                         (pClean == "•" && gap <= 16.0);

            if (borderBetween ||
                (sameVisualBand && isNumberBeforeUnit) ||
                (sameVisualBand && !keepTightUnitWithWord && (gap >= 8.0 || isValueBeforeCapTag || isCapLabelBeforeLowerVal)))
            {
                Flush();
            }
            current.Add(curr);
        }

        Flush();

        // Keep inline standard/clause references like (6.8.9) and (9.2.6.5) attached to phrase labels
        // while preserving colon-separated label/reference columns (e.g. CASING TYPE: | (6.3.10)).
        for (int i = cells.Count - 1; i >= 1; i--)
        {
            var prevCell = cells[i - 1];
            var curCell = cells[i];
            if (!ClauseRefOnlyRegex.IsMatch(curCell.Text)) continue;
            if (prevCell.Text.EndsWith(':') || NumericValueRegex.IsMatch(prevCell.Text) || EngineeringUnitRegex.IsMatch(prevCell.Text)) continue;
            bool borderBetween = vSegs.Any(v =>
                v.X > prevCell.Right - 0.5 && v.X < curCell.Left + 0.5 &&
                v.YBottom - 2.0 <= rowY && v.YTop + 2.0 >= rowY);
            if (borderBetween) continue;

            cells[i - 1] = new FieldCell(
                prevCell.Left,
                curCell.Right,
                Math.Min(prevCell.Bottom, curCell.Bottom),
                Math.Max(prevCell.Top, curCell.Top),
                $"{prevCell.Text} {curCell.Text}");
            cells.RemoveAt(i);
        }

        return cells;
    }

    private static void PlaceSubTableFieldsInSlots(
        List<string> targetRow,
        int startCol,
        int slotCount,
        List<FieldCell> fields,
        SubTableBand band,
        double panelLeft,
        double panelRightBound)
    {
        if (fields.Count == 0) return;

        var colBorders = band.ColBounds;
        int subStartSlot = Math.Min(Math.Max(1, band.PreSubSlots), Math.Max(1, slotCount - band.EffectiveColCount));
        double preSpan = Math.Max(20.0, colBorders[0] - panelLeft);

        int occupiedUntil = -1;
        foreach (var fc in fields)
        {
            double cx = (fc.Left + fc.Right) / 2.0;
            int localSlot = 0;
            if (fc.Left < colBorders[0] - 3.0)
            {
                if (subStartSlot >= 2)
                {
                    double rel = (fc.Left - panelLeft) / preSpan;
                    localSlot = subStartSlot == 2
                        ? (rel >= 0.48 ? 1 : 0)
                        : (rel < 0.40 ? 0 : (rel < 0.72 ? 1 : 2));
                }
            }
            else
            {
                int maxBin = Math.Max(0, band.EffectiveColCount - 1);
                int found = maxBin;
                for (int b = 0; b <= maxBin; b++)
                {
                    double nextB = b + 1 < colBorders.Count ? colBorders[b + 1] : panelRightBound;
                    if (cx <= nextB + 1.5)
                    {
                        found = b;
                        break;
                    }
                }
                localSlot = subStartSlot + found;
            }

            if (occupiedUntil >= 0 && localSlot <= occupiedUntil)
            {
                localSlot = occupiedUntil + 1;
            }
            localSlot = Math.Clamp(localSlot, 0, slotCount - 1);
            int colIdx = startCol + localSlot;
            targetRow[colIdx] = string.IsNullOrEmpty(targetRow[colIdx])
                ? fc.Text
                : $"{targetRow[colIdx]} {fc.Text}";
            occupiedUntil = Math.Max(occupiedUntil, localSlot);
        }
    }

    private static void PlaceKeyValueFieldsInSlots(
        List<string> targetRow,
        int startCol,
        int slotCount,
        List<FieldCell> fields,
        double panelLeft,
        double panelRight,
        bool isLeftPanel = true,
        bool rightIsEmpty = false)
    {
        if (fields.Count == 0) return;
        double span = Math.Max(20.0, panelRight - panelLeft);

        if (isLeftPanel && fields.Count == 1 && rightIsEmpty && IsUpperCaseSectionBanner(fields[0].Text))
        {
            targetRow[startCol] = string.IsNullOrEmpty(targetRow[startCol])
                ? fields[0].Text
                : $"{targetRow[startCol]} {fields[0].Text}";
            return;
        }

        int occupiedUntil = -1;
        for (int i = 0; i < fields.Count; i++)
        {
            var fc = fields[i];
            int localSlot;
            if (i == 0 &&
                (fc.Left <= panelLeft + Math.Min(42.0, span * 0.22) ||
                 (fields.Count == 1 && (IsUpperCaseSectionBanner(fc.Text) && (fc.Left <= panelLeft + span * 0.62 || rightIsEmpty)))))
            {
                localSlot = 0;
            }
            else
            {
                double anchorX = (fc.Right - fc.Left) > span * 0.25 ? fc.Left : (fc.Left + fc.Right) / 2.0;
                double rel = Math.Clamp((anchorX - panelLeft) / span, 0.0, 0.999);
                localSlot = 1 + (int)Math.Floor(rel * (slotCount - 1));
                if (i == fields.Count - 1 && rel >= 0.85 && fc.Text.Length <= 12)
                {
                    localSlot = slotCount - 1;
                }
                else if (i + 1 < fields.Count && NumericValueRegex.IsMatch(fc.Text) && EngineeringUnitRegex.IsMatch(fields[i + 1].Text) && rel >= 0.72)
                {
                    localSlot = Math.Max(localSlot, slotCount - 2);
                }
            }

            int minAllowed = Math.Min(slotCount - 1, occupiedUntil + 1);
            int maxAllowed = Math.Clamp(slotCount - (fields.Count - i), minAllowed, slotCount - 1);
            localSlot = Math.Clamp(localSlot, minAllowed, maxAllowed);

            int colIdx = startCol + localSlot;
            targetRow[colIdx] = string.IsNullOrEmpty(targetRow[colIdx])
                ? fc.Text
                : $"{targetRow[colIdx]} {fc.Text}";
            occupiedUntil = Math.Max(occupiedUntil, localSlot);
        }
    }

    private static void TryLiftMergedRowValue(
        List<string> curRow,
        List<string> nxtRow,
        int panelStartCol,
        int panelSlotCount,
        double panelLeftX,
        double panelRightX,
        List<HSeg> hSegs,
        double curY,
        double nxtY)
    {
        if (string.IsNullOrWhiteSpace(curRow[panelStartCol])) return;
        for (int c = panelStartCol + 1; c < panelStartCol + panelSlotCount; c++)
        {
            if (!string.IsNullOrWhiteSpace(curRow[c])) return;
        }
        if (!string.IsNullOrWhiteSpace(nxtRow[panelStartCol])) return;

        bool nxtHasVal = false;
        for (int c = panelStartCol + 1; c < panelStartCol + panelSlotCount; c++)
        {
            if (!string.IsNullOrWhiteSpace(nxtRow[c])) { nxtHasVal = true; break; }
        }
        if (!nxtHasVal) return;

        double valXMin = panelLeftX + (panelRightX - panelLeftX) * 0.55;
        if (HasHorizontalBorderBetween(hSegs, valXMin, panelRightX - 2.0, curY, nxtY)) return;

        for (int c = panelStartCol + 1; c < panelStartCol + panelSlotCount; c++)
        {
            curRow[c] = nxtRow[c];
            nxtRow[c] = string.Empty;
        }
    }

    private static bool IsUpperCaseSectionBanner(string text)
    {
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return false;
        int letters = text.Count(char.IsLetter);
        int uppers = text.Count(char.IsUpper);
        return letters >= 6 && uppers >= letters * 0.85 && (tokens.Length >= 2 || text.Trim().Length >= 8);
    }

    private static string ExtractGutterText(
        IEnumerable<PdfPigStrikethroughService.WordBox> words,
        double minLeft,
        double maxRight)
    {
        var list = words
            .Where(w => (w.Left + w.Right) / 2.0 >= minLeft && (w.Left + w.Right) / 2.0 <= maxRight)
            .OrderBy(w => w.Left)
            .ToList();
        return list.Count == 0 ? string.Empty : PdfPigStrikethroughService.FormatCellWords(list);
    }

    private static List<string> CreateEmptyRow(int cols) =>
        Enumerable.Repeat(string.Empty, cols).ToList();

    private static List<List<string>> CompactLeftAndRightPanels(List<List<string>> rows, int leftStartCol, int leftSlots, int rightSlots)
    {
        int totalCols = rows[0].Count;
        var keepCols = new List<int> { 0 };

        for (int c = 1; c < leftStartCol; c++)
        {
            if (rows.Any(r => !string.IsNullOrWhiteSpace(r[c]))) keepCols.Add(c);
        }
        for (int c = leftStartCol; c < leftStartCol + leftSlots; c++)
        {
            if (rows.Any(r => !string.IsNullOrWhiteSpace(r[c]))) keepCols.Add(c);
        }
        for (int c = leftStartCol + leftSlots; c < leftStartCol + leftSlots + rightSlots; c++)
        {
            if (rows.Any(r => !string.IsNullOrWhiteSpace(r[c]))) keepCols.Add(c);
        }
        if (rows.Any(r => !string.IsNullOrWhiteSpace(r[totalCols - 1])))
        {
            keepCols.Add(totalCols - 1);
        }

        return rows.Select(r => keepCols.Select(c => r[c]).ToList()).ToList();
    }
}
