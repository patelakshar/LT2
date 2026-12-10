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

    public static List<List<string>> PrepareNormalizedRowsForPage(
        PdfPageContent page,
        bool includeImageReferences,
        out int[] colMap)
    {
        var photos = includeImageReferences && page.Images != null
            ? page.Images.Where(i => i.IsMeaningfulPhoto && !string.IsNullOrWhiteSpace(i.RelativeFileName)).ToList()
            : new List<PdfExtractedImage>();

        bool includePhotoCols = includeImageReferences && photos.Count > 0;
        var rows = BuildNormalizedCsvRows(page, includeImageColumns: includePhotoCols, out colMap);

        if (includeImageReferences && photos.Count > 0)
        {
            if (rows.Count == 0)
            {
                int maxColIdx = photos.Max(p => p.TargetColIndex ?? 0);
                rows.Add(Enumerable.Repeat(string.Empty, maxColIdx + 1).ToList());
                colMap = Enumerable.Range(0, maxColIdx + 1).ToArray();
            }

            foreach (var img in photos)
            {
                int rIdx = Math.Clamp(img.TargetRowIndex ?? 0, 0, rows.Count - 1);
                int rawCol = img.TargetColIndex ?? 0;
                int dispCol = colMap != null ? Array.IndexOf(colMap, rawCol) : rawCol;
                if (dispCol < 0) dispCol = Math.Clamp(rawCol, 0, Math.Max(0, rows[rIdx].Count - 1));
                while (rows[rIdx].Count <= dispCol) rows[rIdx].Add(string.Empty);

                var tag = $"[IMG: {img.RelativeFileName}]";
                if (!rows[rIdx][dispCol].Contains(img.RelativeFileName, StringComparison.OrdinalIgnoreCase))
                {
                    rows[rIdx][dispCol] = string.IsNullOrWhiteSpace(rows[rIdx][dispCol])
                        ? tag
                        : $"{rows[rIdx][dispCol].Trim()} {tag}";
                }
            }
        }

        return rows;
    }

    /// <summary>
    /// Exports extracted PDF pages to clean RFC 4180 CSV format.
    /// </summary>
    public byte[] ExportToCsv(
        List<PdfPageContent> pages,
        bool excludeStruck = false,
        bool includePageHeaders = false,
        bool includeImageReferences = false)
    {
        var sb = new StringBuilder();
        var cleanPages = pages ?? new List<PdfPageContent>();

        bool isFirstPage = true;
        foreach (var page in cleanPages)
        {
            var rows = PrepareNormalizedRowsForPage(page, includeImageReferences, out _);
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

    public enum MarkdownBlockKind
    {
        Heading,
        Paragraph,
        Table,
        Image,
        Footer
    }

    public sealed record MarkdownPageBlock(
        MarkdownBlockKind Kind,
        string? Text = null,
        List<string>? HeaderRow = null,
        List<List<string>>? BodyRows = null,
        PdfExtractedImage? Image = null);

    private static readonly Regex InlineImageTagRegex = new(@"\[IMG:\s*[^\]]+\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ClauseHeadingRegex = new(@"^(?:Annex\s+[A-Z]\b|Special\s+Notes$|API\s+Foreword$|Foreword$|Introduction$|Bibliography$|(?:\d+(?:\.\d+){0,2})\s+[A-Z][A-Za-z0-9\s,\-()/]+)$", RegexOptions.Compiled);
    private static readonly Regex FigureOrTableCaptionRegex = new(@"^(?:Figure|Table)\s+(?:\d+|[A-Z]\.\d+)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ListOrNoteStartRegex = new(@"^(?:[a-z]\)|[0-9]{1,3}\)|NOTE\b|\u2022|-|\*)\s", RegexOptions.Compiled);

    /// <summary>
    /// Segments a page into clean headings, paragraphs, GFM tables, embedded figures, and footer metadata
    /// shared by both Markdown (.md) export and Rendered Document Preview.
    /// </summary>
    public static List<MarkdownPageBlock> BuildMarkdownBlocksForPage(
        PdfPageContent page,
        bool excludeStruck = false,
        bool includeImageReferences = true)
    {
        var blocks = new List<MarkdownPageBlock>();
        if (page == null) return blocks;

        var photos = includeImageReferences && page.Images != null
            ? page.Images.Where(i => i.IsMeaningfulPhoto && !string.IsNullOrWhiteSpace(i.RelativeFileName)).ToList()
            : new List<PdfExtractedImage>();

        bool isBlank = page.ExtractionType.Contains("Blank", StringComparison.OrdinalIgnoreCase);
        if (isBlank && photos.Count == 0)
        {
            return blocks;
        }

        var rawNormalized = isBlank
            ? new List<List<string>>()
            : BuildNormalizedCsvRows(page, includeImageColumns: false, out _);

        var cleanRows = new List<List<string>>();
        var cleanRowSourceIndices = new List<int>();
        for (int i = 0; i < rawNormalized.Count; i++)
        {
            var rawRow = rawNormalized[i];
            if (rawRow == null || rawRow.Count == 0) continue;

            var normRow = rawRow.Select(c =>
            {
                var txt = PdfPigStrikethroughService.NormalizeCellText(c ?? string.Empty);
                if (photos.Count > 0)
                {
                    txt = InlineImageTagRegex.Replace(txt, string.Empty).Trim();
                }
                if (excludeStruck)
                {
                    txt = StruckSpanRegex.Replace(txt, string.Empty).Trim();
                }
                return txt;
            }).ToList();

            if (normRow.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                cleanRows.Add(normRow);
                cleanRowSourceIndices.Add(i);
            }
        }

        // Handle pages that only contain figures/diagrams with zero extracted text rows
        if (cleanRows.Count == 0)
        {
            foreach (var img in photos)
            {
                blocks.Add(new MarkdownPageBlock(MarkdownBlockKind.Image, Text: img.NearbyCaption, Image: img));
            }
            return blocks;
        }

        // Peel off trailing/leading running page metadata banners from wide multi-column tables (e.g. "M5TY-5-14-4007-Rev 1 | 3 of 5")
        string? topBannerText = null;
        string? bottomBannerText = null;
        int pageMaxNonEmptyCols = cleanRows.Max(r => r.Count(c => !string.IsNullOrWhiteSpace(c)));

        static bool LooksLikeBannerRow(List<string> row, int totalNonEmptyCols)
        {
            if (totalNonEmptyCols < 3) return false;
            var nonEmpty = row.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
            if (nonEmpty.Count == 0 || nonEmpty.Count > 2) return false;
            var joined = string.Join(" ", nonEmpty);
            if (row.Count >= 3 && nonEmpty.Count <= 2 &&
                Regex.IsMatch(joined, @"(?:Rev\.?\s*\d+|\b\d+\s+of\s+\d+\b|\bPage\s+\d+\b|Metric\s+units\b|^DEP\b)", RegexOptions.IgnoreCase))
            {
                return true;
            }
            return false;
        }

        if (cleanRows.Count >= 2 && LooksLikeBannerRow(cleanRows[^1], pageMaxNonEmptyCols))
        {
            var lastParts = cleanRows[^1].Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => WhitespaceRegex.Replace(c.Trim(), " "));
            bottomBannerText = string.Join(" · ", lastParts);
            cleanRows.RemoveAt(cleanRows.Count - 1);
            cleanRowSourceIndices.RemoveAt(cleanRowSourceIndices.Count - 1);
        }

        if (cleanRows.Count >= 2 && LooksLikeBannerRow(cleanRows[0], pageMaxNonEmptyCols))
        {
            var firstParts = cleanRows[0].Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => WhitespaceRegex.Replace(c.Trim(), " "));
            topBannerText = string.Join(" · ", firstParts);
            cleanRows.RemoveAt(0);
            cleanRowSourceIndices.RemoveAt(0);
        }

        if (!string.IsNullOrWhiteSpace(topBannerText))
        {
            blocks.Add(new MarkdownPageBlock(MarkdownBlockKind.Footer, Text: topBannerText));
        }

        // Identify genuine multi-column table rows vs single-cell prose/heading/caption lines
        int firstMultiCol = -1;
        int lastMultiCol = -1;
        for (int i = 0; i < cleanRows.Count; i++)
        {
            int nonEmptyCount = cleanRows[i].Count(c => !string.IsNullOrWhiteSpace(c));
            if (nonEmptyCount >= 2)
            {
                if (firstMultiCol < 0) firstMultiCol = i;
                lastMultiCol = i;
            }
        }

        var rowIsProse = new bool[cleanRows.Count];
        for (int i = 0; i < cleanRows.Count; i++)
        {
            var nonEmpty = cleanRows[i].Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
            if (nonEmpty.Count != 1)
            {
                rowIsProse[i] = false;
                continue;
            }

            if (firstMultiCol < 0 || i < firstMultiCol || i > lastMultiCol)
            {
                rowIsProse[i] = true;
                continue;
            }

            // Inside a mixed page: separate genuine prose sentences, headings, or Figure/Table captions from tables,
            // while preserving short 1-2 word subheaders (e.g. "Pipes", "Flanges") inside contiguous tables.
            var single = WhitespaceRegex.Replace(nonEmpty[0], " ");
            bool isExplicitBlockBreak =
                FigureOrTableCaptionRegex.IsMatch(single) ||
                ClauseHeadingRegex.IsMatch(single) ||
                (single.Length >= 48 && single.Contains(' ') && Regex.Matches(single, @"\b[a-z]{2,}\b").Count >= 4);
            rowIsProse[i] = isExplicitBlockBreak;
        }

        // Track where each block came from (source row index range) so images attach cleanly to captions or target rows
        var rawBlocks = new List<(MarkdownPageBlock Block, int StartSrcIdx, int EndSrcIdx)>();

        void EmitProseRun(int start, int end)
        {
            var paragraphBuf = new List<string>();

            void FlushParagraph()
            {
                if (paragraphBuf.Count == 0) return;
                rawBlocks.Add((
                    new MarkdownPageBlock(MarkdownBlockKind.Paragraph, Text: string.Join(" ", paragraphBuf)),
                    cleanRowSourceIndices[start],
                    cleanRowSourceIndices[end - 1]));
                paragraphBuf.Clear();
            }

            for (int k = start; k < end; k++)
            {
                var single = cleanRows[k].FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))?.Trim() ?? string.Empty;
                single = WhitespaceRegex.Replace(single, " ");
                if (single.Length == 0) continue;

                int srcIdx = cleanRowSourceIndices[k];
                bool isCaption = FigureOrTableCaptionRegex.IsMatch(single);
                bool isHeading = !isCaption &&
                                 single.Length <= 88 &&
                                 !single.EndsWith('.') &&
                                 !single.EndsWith(';') &&
                                 !single.EndsWith(',') &&
                                 (ClauseHeadingRegex.IsMatch(single) ||
                                  Regex.IsMatch(single, @"^\d+(?:\.\d+){1,3}\s+[A-Z]"));
                bool isStandaloneNumberOrTermHeader =
                    Regex.IsMatch(single, @"^\d+(?:\.\d+)*$") ||
                    (paragraphBuf.Count == 1 && Regex.IsMatch(paragraphBuf[0], @"^\d+\.\d+$") && single.Length <= 55 && !single.Contains('.'));
                bool startsReferenceItem = Regex.IsMatch(single, @"^(?:ASME|ASTM|AWS|DIN|EN|HI|IEC|IEEE|ISA|ISO|MSS|NACE|NFPA|SSPC|AGMA|ABMA|ANSI)\b");
                bool startsNewItem = ListOrNoteStartRegex.IsMatch(single) ||
                                     isStandaloneNumberOrTermHeader ||
                                     startsReferenceItem ||
                                     Regex.IsMatch(single, @"^(?:\d+(?:\.\d+)+\s+|z\s+\d+(?:\.\d+)+|Key$|where$|Annex\s+[A-Z]\b|[A-Za-z]\s*=\s*)");

                if (isCaption || isHeading)
                {
                    FlushParagraph();
                    rawBlocks.Add((
                        new MarkdownPageBlock(isCaption ? MarkdownBlockKind.Paragraph : MarkdownBlockKind.Heading, Text: isCaption ? $"**{single}**" : single),
                        srcIdx,
                        srcIdx));
                    continue;
                }

                if (startsNewItem && paragraphBuf.Count > 0)
                {
                    FlushParagraph();
                }

                // Soft-hyphen handling at end of wrapped standard line
                if (paragraphBuf.Count > 0 && paragraphBuf[^1].EndsWith('-') && !paragraphBuf[^1].EndsWith(" -") && char.IsLower(single[0]))
                {
                    paragraphBuf[^1] = paragraphBuf[^1][..^1] + single;
                }
                else
                {
                    paragraphBuf.Add(single);
                }

                if (single.EndsWith('.') || single.EndsWith(':') || isStandaloneNumberOrTermHeader || (startsReferenceItem && single.Length < 85))
                {
                    FlushParagraph();
                }
            }
            FlushParagraph();
        }

        void EmitTableRun(int start, int end)
        {
            var runRows = cleanRows.Skip(start).Take(end - start).ToList();
            if (runRows.Count == 0) return;

            int rawWidth = runRows.Max(r => r.Count);
            var activeCols = new List<int>();
            for (int c = 0; c < rawWidth; c++)
            {
                if (runRows.Any(r => c < r.Count && !string.IsNullOrWhiteSpace(r[c])))
                {
                    activeCols.Add(c);
                }
            }
            if (activeCols.Count == 0) return;

            var compactRows = runRows
                .Select(r => activeCols.Select(c => c < r.Count ? r[c] : string.Empty).ToList())
                .ToList();

            int tableCols = activeCols.Count;
            if (tableCols == 1)
            {
                EmitProseRun(start, end);
                return;
            }

            bool firstRowLooksLikeData = LooksLikeChecklistOrDataRow(compactRows[0]);
            List<string> headerRow;
            int dataStartIdx;
            if (firstRowLooksLikeData || compactRows.Count == 1)
            {
                headerRow = Enumerable.Repeat(string.Empty, tableCols).ToList();
                dataStartIdx = 0;
            }
            else
            {
                headerRow = PadCells(compactRows[0], tableCols);
                dataStartIdx = 1;
            }

            var bodyRows = new List<List<string>>();
            for (int i = dataStartIdx; i < compactRows.Count; i++)
            {
                bodyRows.Add(PadCells(compactRows[i], tableCols));
            }

            rawBlocks.Add((
                new MarkdownPageBlock(MarkdownBlockKind.Table, HeaderRow: headerRow, BodyRows: bodyRows),
                cleanRowSourceIndices[start],
                cleanRowSourceIndices[end - 1]));
        }

        int cursor = 0;
        while (cursor < cleanRows.Count)
        {
            bool proseMode = rowIsProse[cursor];
            int runStart = cursor;
            while (cursor < cleanRows.Count && rowIsProse[cursor] == proseMode)
            {
                cursor++;
            }

            if (proseMode)
            {
                EmitProseRun(runStart, cursor);
            }
            else
            {
                EmitTableRun(runStart, cursor);
            }
        }

        // Attach images cleanly near matched Figure captions or target rows (without cluttering unrelated headers)
        var unplacedImages = new List<PdfExtractedImage>(photos);
        var insertedImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in rawBlocks)
        {
            // Insert figure diagram immediately before its Figure caption line
            if (entry.Block.Kind == MarkdownBlockKind.Paragraph &&
                entry.Block.Text != null &&
                FigureOrTableCaptionRegex.IsMatch(entry.Block.Text.Trim('*')))
            {
                var capPlain = entry.Block.Text.Trim('*');
                var capMatch = Regex.Match(capPlain, @"^Figure\s+(?<num>\d+|[A-Z]\.\d+)\b", RegexOptions.IgnoreCase);
                foreach (var img in unplacedImages.ToList())
                {
                    bool matchesCap = capMatch.Success &&
                        !string.IsNullOrWhiteSpace(img.NearbyCaption) &&
                        Regex.IsMatch(img.NearbyCaption, $@"\bFigure\s+{Regex.Escape(capMatch.Groups["num"].Value)}\b", RegexOptions.IgnoreCase);
                    if (matchesCap && insertedImages.Add(img.ImageId))
                    {
                        blocks.Add(new MarkdownPageBlock(MarkdownBlockKind.Image, Text: capPlain, Image: img));
                        unplacedImages.Remove(img);
                    }
                }
            }

            blocks.Add(entry.Block);

            // Or place image anchored by target row directly after its hosting block
            foreach (var img in unplacedImages.ToList())
            {
                int targetIdx = img.TargetRowIndex ?? 0;
                if (targetIdx >= entry.StartSrcIdx && targetIdx <= entry.EndSrcIdx && insertedImages.Add(img.ImageId))
                {
                    blocks.Add(new MarkdownPageBlock(MarkdownBlockKind.Image, Text: img.NearbyCaption, Image: img));
                    unplacedImages.Remove(img);
                }
            }
        }

        foreach (var rem in unplacedImages)
        {
            if (insertedImages.Add(rem.ImageId))
            {
                blocks.Add(new MarkdownPageBlock(MarkdownBlockKind.Image, Text: rem.NearbyCaption, Image: rem));
            }
        }

        if (!string.IsNullOrWhiteSpace(bottomBannerText))
        {
            blocks.Add(new MarkdownPageBlock(MarkdownBlockKind.Footer, Text: bottomBannerText));
        }

        return blocks;
    }

    /// <summary>
    /// Generates clean GitHub-Flavored Markdown (.md) with structured headings, fluent prose paragraphs,
    /// compact GFM pipe tables with &lt;br&gt; line breaks, ~~strikethrough~~ preservation, and figure links.
    /// </summary>
    public static string BuildMarkdownDocument(
        string documentTitle,
        IReadOnlyList<PdfPageContent> pages,
        bool excludeStruck = false,
        bool includeImageReferences = true)
    {
        var sb = new StringBuilder();
        var cleanPages = pages ?? Array.Empty<PdfPageContent>();
        string cleanTitle = string.IsNullOrWhiteSpace(documentTitle)
            ? "Extracted Document"
            : Path.GetFileNameWithoutExtension(documentTitle.Trim());

        sb.AppendLine($"# {cleanTitle}");
        sb.AppendLine();

        bool multiPage = cleanPages.Count > 1;
        foreach (var page in cleanPages)
        {
            var blocks = BuildMarkdownBlocksForPage(page, excludeStruck, includeImageReferences);
            if (blocks.Count == 0) continue;

            if (multiPage)
            {
                sb.AppendLine($"## Page {page.PageNumber}");
                sb.AppendLine();
            }

            foreach (var block in blocks)
            {
                switch (block.Kind)
                {
                    case MarkdownBlockKind.Heading:
                        if (!string.IsNullOrWhiteSpace(block.Text))
                        {
                            sb.AppendLine($"### {block.Text}");
                            sb.AppendLine();
                        }
                        break;

                    case MarkdownBlockKind.Paragraph:
                        if (!string.IsNullOrWhiteSpace(block.Text))
                        {
                            sb.AppendLine(block.Text);
                            sb.AppendLine();
                        }
                        break;

                    case MarkdownBlockKind.Table:
                        if (block.HeaderRow != null && block.BodyRows != null)
                        {
                            int colCount = block.HeaderRow.Count;
                            sb.AppendLine("| " + string.Join(" | ", block.HeaderRow.Select(FormatMarkdownCell)) + " |");
                            sb.AppendLine("| " + string.Join(" | ", Enumerable.Repeat("---", colCount)) + " |");
                            foreach (var dataRow in block.BodyRows)
                            {
                                sb.AppendLine("| " + string.Join(" | ", dataRow.Select(FormatMarkdownCell)) + " |");
                            }
                            sb.AppendLine();
                        }
                        break;

                    case MarkdownBlockKind.Image:
                        if (block.Image != null && !string.IsNullOrWhiteSpace(block.Image.RelativeFileName))
                        {
                            var alt = string.IsNullOrWhiteSpace(block.Text)
                                ? (string.IsNullOrWhiteSpace(block.Image.NearbyCaption) ? block.Image.ImageId : block.Image.NearbyCaption)
                                : block.Text;
                            alt = alt.Replace("[", "(").Replace("]", ")");
                            sb.AppendLine($"![{alt}](images/{block.Image.RelativeFileName})");
                            sb.AppendLine();
                        }
                        break;

                    case MarkdownBlockKind.Footer:
                        if (!string.IsNullOrWhiteSpace(block.Text))
                        {
                            sb.AppendLine($"*{block.Text}*");
                            sb.AppendLine();
                        }
                        break;
                }
            }
        }

        return sb.ToString().TrimEnd() + Environment.NewLine;
    }

    public byte[] ExportToMarkdown(
        string documentTitle,
        IReadOnlyList<PdfPageContent> pages,
        bool excludeStruck = false,
        bool includeImageReferences = true)
    {
        var md = BuildMarkdownDocument(documentTitle, pages, excludeStruck, includeImageReferences);
        return Encoding.UTF8.GetBytes(md);
    }

    private static string FormatMarkdownCell(string? cell)
    {
        if (string.IsNullOrWhiteSpace(cell)) return string.Empty;
        var clean = cell.Replace("\r\n", "\n").Replace("\r", "\n").Trim();
        clean = clean.Replace("|", "\\|");
        var lines = clean.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => WhitespaceRegex.Replace(l.Trim(), " "))
            .Where(l => l.Length > 0);
        return string.Join(" <br> ", lines);
    }

    private static List<string> PadCells(List<string> row, int colCount)
    {
        if (row.Count == colCount) return row;
        var padded = new List<string>(colCount);
        padded.AddRange(row);
        while (padded.Count < colCount) padded.Add(string.Empty);
        return padded;
    }

    private static bool LooksLikeChecklistOrDataRow(List<string> row)
    {
        var firstNonEmpty = row.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))?.Trim() ?? string.Empty;
        if (firstNonEmpty.Length == 0) return true;
        if (Regex.IsMatch(firstNonEmpty, @"^(?:[a-z]\.|[0-9]{1,3}\.|\([a-z0-9]+\))\s", RegexOptions.IgnoreCase))
            return true;
        if (Regex.IsMatch(firstNonEmpty, @"^\d+(?:\.\d+)*$"))
            return true;
        return false;
    }

    /// <summary>
    /// Builds a self-contained HTML visual table preview referencing images under ./images/.
    /// </summary>
    public string BuildVisualHtmlPreview(
        string documentTitle,
        List<PdfPageContent> pages,
        bool excludeStruck = false,
        string imageBasePath = "images")
    {
        var cleanPages = pages ?? new List<PdfPageContent>();
        var sb = new StringBuilder();
        var encodedTitle = System.Net.WebUtility.HtmlEncode(documentTitle);
        var cleanPrefix = string.IsNullOrWhiteSpace(imageBasePath) ? string.Empty : imageBasePath.TrimEnd('/') + "/";

        sb.AppendLine("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"/>");
        sb.AppendLine($"<title>{encodedTitle} - CSV Visual Preview</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("body{font-family:-apple-system,Segoe UI,Roboto,sans-serif;margin:24px;background:#f8fafc;color:#0f172a;}");
        sb.AppendLine(".page-card{background:#fff;border:1px solid #cbd5e1;border-radius:8px;margin-bottom:24px;overflow:hidden;box-shadow:0 1px 3px rgba(0,0,0,.05);}");
        sb.AppendLine(".page-hdr{background:#f1f5f9;padding:10px 16px;font-weight:600;border-bottom:1px solid #cbd5e1;display:flex;justify-content:space-between;font-size:14px;}");
        sb.AppendLine(".grid-wrap{overflow-x:auto;}");
        sb.AppendLine("table{border-collapse:collapse;width:100%;font-size:13px;}");
        sb.AppendLine("th,td{border:1px solid #e2e8f0;padding:6px 10px;vertical-align:top;text-align:left;}");
        sb.AppendLine("th{background:#f8fafc;font-weight:600;}");
        sb.AppendLine("del{color:#b91c1c;background:#fee2e2;padding:0 2px;border-radius:2px;}");
        sb.AppendLine(".cell-img{display:inline-block;margin-top:4px;border:1px solid #cbd5e1;border-radius:4px;padding:2px;background:#fff;max-height:90px;max-width:260px;}");
        sb.AppendLine(".extra-imgs{padding:12px 16px;background:#f8fafc;border-top:1px solid #e2e8f0;display:flex;flex-wrap:wrap;gap:12px;}");
        sb.AppendLine(".fig-card{background:#fff;border:1px solid #cbd5e1;border-radius:6px;padding:8px;max-width:300px;font-size:12px;}");
        sb.AppendLine(".fig-card img{max-height:180px;max-width:100%;display:block;margin-bottom:4px;}");
        sb.AppendLine("</style></head><body>");
        sb.AppendLine($"<h2>{encodedTitle} &mdash; Visual CSV &amp; Image Preview</h2>");

        foreach (var page in cleanPages)
        {
            var photos = (page.Images ?? new List<PdfExtractedImage>())
                .Where(i => i.IsMeaningfulPhoto && !string.IsNullOrWhiteSpace(i.RelativeFileName))
                .ToList();
            var rows = BuildNormalizedCsvRows(page, includeImageColumns: photos.Count > 0, out var colMap);
            var renderedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            sb.AppendLine("<div class=\"page-card\">");
            sb.AppendLine($"<div class=\"page-hdr\"><span>Page {page.PageNumber} ({System.Net.WebUtility.HtmlEncode(page.ExtractionType)})</span><span>{rows.Count} rows &middot; {photos.Count} image(s)</span></div>");

            if (rows.Count > 0)
            {
                sb.AppendLine("<div class=\"grid-wrap\"><table>");
                for (int rIdx = 0; rIdx < rows.Count; rIdx++)
                {
                    var row = rows[rIdx];
                    string tag = rIdx == 0 ? "th" : "td";
                    sb.AppendLine("<tr>");
                    for (int cIdx = 0; cIdx < row.Count; cIdx++)
                    {
                        var cellText = PdfPigStrikethroughService.NormalizeCellText(row[cIdx] ?? string.Empty);
                        if (excludeStruck)
                        {
                            cellText = StruckSpanRegex.Replace(cellText, string.Empty).Trim();
                        }

                        var cellSb = new StringBuilder();
                        AppendHtmlCellText(cellSb, cellText);

                        int rawCol = (colMap != null && cIdx < colMap.Length) ? colMap[cIdx] : cIdx;
                        foreach (var img in photos.Where(i => i.TargetRowIndex == rIdx && i.TargetColIndex == rawCol))
                        {
                            renderedIds.Add(img.ImageId);
                            var src = System.Net.WebUtility.HtmlEncode($"{cleanPrefix}{img.RelativeFileName}");
                            var alt = System.Net.WebUtility.HtmlEncode(img.NearbyCaption ?? img.ImageId);
                            if (cellSb.Length > 0) cellSb.Append("<br/>");
                            cellSb.Append($"<img class=\"cell-img\" src=\"{src}\" alt=\"{alt}\" title=\"{alt}\"/>");
                        }

                        sb.Append($"<{tag}>{cellSb}</{tag}>");
                    }
                    sb.AppendLine("</tr>");
                }
                sb.AppendLine("</table></div>");
            }

            var remainingPhotos = photos.Where(i => !renderedIds.Contains(i.ImageId)).ToList();
            if (remainingPhotos.Count > 0)
            {
                sb.AppendLine("<div class=\"extra-imgs\">");
                foreach (var img in remainingPhotos)
                {
                    var src = System.Net.WebUtility.HtmlEncode($"{cleanPrefix}{img.RelativeFileName}");
                    var cap = System.Net.WebUtility.HtmlEncode(img.NearbyCaption ?? img.RelativeFileName);
                    sb.Append("<div class=\"fig-card\">");
                    sb.Append($"<img src=\"{src}\" alt=\"{cap}\"/>");
                    sb.Append($"<div><strong>{System.Net.WebUtility.HtmlEncode(img.ImageId)}</strong> &middot; {cap}</div>");
                    sb.Append("</div>");
                }
                sb.AppendLine("</div>");
            }

            sb.AppendLine("</div>");
        }

        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    private static void AppendHtmlCellText(StringBuilder sb, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        int pos = 0;
        foreach (Match m in StruckSpanRegex.Matches(text))
        {
            if (m.Index > pos) sb.Append(System.Net.WebUtility.HtmlEncode(text[pos..m.Index]));
            sb.Append($"<del>{System.Net.WebUtility.HtmlEncode(m.Groups[1].Value)}</del>");
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) sb.Append(System.Net.WebUtility.HtmlEncode(text[pos..]));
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
