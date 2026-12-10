using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

// Exports extracted PDF pages to CSV or OpenXML Excel (.xlsx).
public class ExportService
{
    private sealed record EmbeddedExcelImage(
        string ImageId,
        string MediaEntryName,
        string MediaRelativeTarget,
        byte[] PngBytes,
        int RowIndex,
        int ColIndex,
        long CxEmu,
        long CyEmu,
        double RowHeightPt,
        double ColWidthChars);

    private static readonly Regex StruckSpanRegex = new(@"~~(.*?)~~", RegexOptions.Compiled);
    private readonly CsvExportService _csvExportService;

    public ExportService(CsvExportService? csvExportService = null)
    {
        _csvExportService = csvExportService ?? new CsvExportService();
    }

    public byte[] ExportToCsv(
        List<PdfPageContent> pages,
        bool excludeStruck = false,
        bool includePageHeaders = false,
        bool includeImageReferences = false)
    {
        return _csvExportService.ExportToCsv(pages, excludeStruck, includePageHeaders, includeImageReferences);
    }

    public byte[] ExportToMarkdown(
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruck = false,
        bool includeImageReferences = true)
    {
        var title = string.IsNullOrWhiteSpace(document?.OriginalFileName) ? "Extracted Document" : document.OriginalFileName;
        return _csvExportService.ExportToMarkdown(title, pages, excludeStruck, includeImageReferences);
    }

    public byte[] ExportToExcel(
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruck = false,
        string? imageFolder = null)
    {
        using var ms = new MemoryStream();
        CreateExcelFile(ms, document, pages, excludeStruck, imageFolder);
        return ms.ToArray();
    }

    public byte[] ExportToCsvZipPackage(
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruck = false,
        string? imageFolder = null)
    {
        var baseName = Path.GetFileNameWithoutExtension(string.IsNullOrWhiteSpace(document?.OriginalFileName) ? "extracted" : document.OriginalFileName);
        var cleanPages = pages ?? new List<PdfPageContent>();

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var csvBytes = _csvExportService.ExportToCsv(cleanPages, excludeStruck, includePageHeaders: false, includeImageReferences: true);
            var csvEntry = zip.CreateEntry($"{baseName}_extracted.csv", CompressionLevel.Optimal);
            using (var es = csvEntry.Open())
            {
                es.Write(csvBytes, 0, csvBytes.Length);
            }

            var html = _csvExportService.BuildVisualHtmlPreview(document?.OriginalFileName ?? baseName, cleanPages, excludeStruck, imageBasePath: "images");
            var htmlBytes = Encoding.UTF8.GetBytes(html);
            var htmlEntry = zip.CreateEntry($"{baseName}_preview.html", CompressionLevel.Optimal);
            using (var es = htmlEntry.Open())
            {
                es.Write(htmlBytes, 0, htmlBytes.Length);
            }

            if (!string.IsNullOrWhiteSpace(imageFolder) && Directory.Exists(imageFolder))
            {
                WriteImagesToZipArchive(zip, cleanPages, imageFolder);
            }
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Creates the unified, ready-to-deliver client bundle containing clean Markdown (.md),
    /// extracted figures/logos under images/, structured Excel (.xlsx), and RFC 4180 CSV.
    /// </summary>
    public byte[] ExportDeliverableZipPackage(
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruck = false,
        string? imageFolder = null)
    {
        var baseName = Path.GetFileNameWithoutExtension(string.IsNullOrWhiteSpace(document?.OriginalFileName) ? "deliverable" : document.OriginalFileName);
        var cleanPages = pages ?? new List<PdfPageContent>();

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var mdBytes = ExportToMarkdown(document!, cleanPages, excludeStruck, includeImageReferences: true);
            var mdEntry = zip.CreateEntry($"{baseName}.md", CompressionLevel.Optimal);
            using (var es = mdEntry.Open())
            {
                es.Write(mdBytes, 0, mdBytes.Length);
            }

            var xlsxBytes = ExportToExcel(document!, cleanPages, excludeStruck, imageFolder);
            var xlsxEntry = zip.CreateEntry($"{baseName}.xlsx", CompressionLevel.Optimal);
            using (var es = xlsxEntry.Open())
            {
                es.Write(xlsxBytes, 0, xlsxBytes.Length);
            }

            var csvBytes = _csvExportService.ExportToCsv(cleanPages, excludeStruck, includePageHeaders: false, includeImageReferences: true);
            var csvEntry = zip.CreateEntry($"{baseName}.csv", CompressionLevel.Optimal);
            using (var es = csvEntry.Open())
            {
                es.Write(csvBytes, 0, csvBytes.Length);
            }

            if (!string.IsNullOrWhiteSpace(imageFolder) && Directory.Exists(imageFolder))
            {
                WriteImagesToZipArchive(zip, cleanPages, imageFolder);
            }
        }

        return ms.ToArray();
    }

    private static void WriteImagesToZipArchive(ZipArchive zip, List<PdfPageContent> cleanPages, string imageFolder)
    {
        var addedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var img in cleanPages
            .SelectMany(p => p.Images ?? Enumerable.Empty<PdfExtractedImage>())
            .Where(i => i.IsMeaningfulPhoto && !string.IsNullOrWhiteSpace(i.RelativeFileName)))
        {
            var safeName = Path.GetFileName(img.RelativeFileName);
            if (!addedFiles.Add(safeName)) continue;

            var fullImgPath = Path.Combine(imageFolder, safeName);
            if (!File.Exists(fullImgPath)) continue;

            var imgBytes = File.ReadAllBytes(fullImgPath);
            var imgEntry = zip.CreateEntry($"images/{safeName}", CompressionLevel.Optimal);
            using var es = imgEntry.Open();
            es.Write(imgBytes, 0, imgBytes.Length);
        }
    }

    private void CreateExcelFile(
        MemoryStream ms,
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruck,
        string? imageFolder)
    {
        var cleanPages = pages ?? new List<PdfPageContent>();
        if (cleanPages.Count == 0)
        {
            cleanPages = new List<PdfPageContent> { new() { PageNumber = 1, TableRows = new() } };
        }

        var perSheetImages = new List<List<EmbeddedExcelImage>>(cleanPages.Count);
        var mediaHashToFile = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < cleanPages.Count; i++)
        {
            perSheetImages.Add(ResolveSheetImages(cleanPages[i], i + 1, imageFolder, mediaHashToFile));
        }

        var drawingSheetIndices = Enumerable.Range(0, cleanPages.Count)
            .Where(i => perSheetImages[i].Count > 0)
            .Select(i => i + 1)
            .ToList();

        using var zip = new ZipArchive(ms, ZipArchiveMode.Create, true);

        WriteZipEntry(zip, "[Content_Types].xml", GenerateContentTypesXml(cleanPages.Count, drawingSheetIndices));
        WriteZipEntry(zip, "_rels/.rels", GenerateRootRelsXml());
        WriteZipEntry(zip, "xl/workbook.xml", GenerateWorkbookXml(cleanPages));
        WriteZipEntry(zip, "xl/_rels/workbook.xml.rels", GenerateWorkbookRelsXml(cleanPages.Count));
        WriteZipEntry(zip, "xl/styles.xml", GenerateStylesXml());

        var writtenMedia = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < cleanPages.Count; i++)
        {
            int sheetNum = i + 1;
            var p = cleanPages[i];
            var imgs = perSheetImages[i];
            var sheetXml = GenerateWorksheetXml(p, excludeStruck, imgs);
            WriteZipEntry(zip, $"xl/worksheets/sheet{sheetNum}.xml", sheetXml);

            if (imgs.Count > 0)
            {
                WriteZipEntry(zip, $"xl/worksheets/_rels/sheet{sheetNum}.xml.rels", GenerateWorksheetDrawingRelsXml(sheetNum));
                WriteZipEntry(zip, $"xl/drawings/_rels/drawing{sheetNum}.xml.rels", GenerateDrawingImageRelsXml(imgs));
                WriteZipEntry(zip, $"xl/drawings/drawing{sheetNum}.xml", GenerateDrawingXml(imgs));
                foreach (var img in imgs)
                {
                    if (writtenMedia.Add(img.MediaEntryName))
                    {
                        WriteBinaryZipEntry(zip, img.MediaEntryName, img.PngBytes);
                    }
                }
            }
        }
    }

    private static List<EmbeddedExcelImage> ResolveSheetImages(
        PdfPageContent page,
        int sheetNum,
        string? imageFolder,
        Dictionary<string, string>? mediaHashToFile = null)
    {
        var result = new List<EmbeddedExcelImage>();
        if (string.IsNullOrWhiteSpace(imageFolder) || !Directory.Exists(imageFolder) || page.Images == null)
        {
            return result;
        }

        var rows = page.TableRows ?? new List<List<string>>();
        if (rows.Count == 0) return result;

        int imgCounter = 0;
        foreach (var img in page.Images.Where(i => i.IsMeaningfulPhoto && !string.IsNullOrWhiteSpace(i.RelativeFileName)))
        {
            var fullPath = Path.Combine(imageFolder, img.RelativeFileName);
            if (!File.Exists(fullPath)) continue;

            int rowIdx = img.TargetRowIndex ?? -1;
            int colIdx = img.TargetColIndex ?? -1;
            if (rowIdx < 0 || colIdx < 0 || rowIdx >= rows.Count || colIdx >= rows[rowIdx].Count)
            {
                var marker = $"[IMG: {img.ImageId}]";
                for (int r = 0; r < rows.Count && rowIdx < 0; r++)
                {
                    for (int c = 0; c < rows[r].Count; c++)
                    {
                        if (!string.IsNullOrEmpty(rows[r][c]) && rows[r][c].Contains(marker, StringComparison.OrdinalIgnoreCase))
                        {
                            rowIdx = r;
                            colIdx = c;
                            break;
                        }
                    }
                }
            }

            if (rowIdx < 0 || colIdx < 0)
            {
                rowIdx = 0;
                colIdx = 0;
            }

            byte[] pngBytes = File.ReadAllBytes(fullPath);
            if (pngBytes.Length == 0) continue;

            imgCounter++;
            // Size PNG at true PDF physical points (1 pt = 12700 EMU) so Excel shows it matching the PDF layout cleanly.
            double dispWpt = img.BoundsWidth >= 18.0 ? img.BoundsWidth : Math.Max(40.0, img.WidthPx * 0.75);
            double dispHpt = img.BoundsHeight >= 18.0 ? img.BoundsHeight : Math.Max(20.0, img.HeightPx * 0.75);
            double fitScale = Math.Min(1.0, Math.Min(220.0 / Math.Max(1.0, dispWpt), 140.0 / Math.Max(1.0, dispHpt)));
            dispWpt *= fitScale;
            dispHpt *= fitScale;

            long cxEmu = Math.Max(95250L, (long)Math.Round(dispWpt * 12700.0));
            long cyEmu = Math.Max(95250L, (long)Math.Round(dispHpt * 12700.0));
            double rowHt = Math.Min(140.0, Math.Max(34.0, dispHpt + 8.0));
            double colW = Math.Clamp(dispWpt / 5.2 + 2.0, 14.0, 48.0);

            string mediaFile;
            if (mediaHashToFile != null)
            {
                var hashKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pngBytes));
                if (!mediaHashToFile.TryGetValue(hashKey, out mediaFile!))
                {
                    mediaFile = $"sheet{sheetNum}_img{imgCounter}.png";
                    mediaHashToFile[hashKey] = mediaFile;
                }
            }
            else
            {
                mediaFile = $"sheet{sheetNum}_img{imgCounter}.png";
            }
            result.Add(new EmbeddedExcelImage(
                img.ImageId,
                $"xl/media/{mediaFile}",
                $"../media/{mediaFile}",
                pngBytes,
                rowIdx,
                colIdx,
                cxEmu,
                cyEmu,
                rowHt,
                colW));
        }

        return result;
    }

    private static string GenerateRootRelsXml() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n" +
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n" +
        "  <Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>\n" +
        "</Relationships>";

    private static string GenerateWorkbookRelsXml(int sheetCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
        sb.AppendLine("  <Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
        for (int i = 0; i < sheetCount; i++)
        {
            sb.AppendLine($"  <Relationship Id=\"rId{i + 2}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>");
        }
        sb.AppendLine("</Relationships>");
        return sb.ToString();
    }

    private static string GenerateWorkbookXml(List<PdfPageContent> pages)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");
        sb.AppendLine("  <sheets>");
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < pages.Count; i++)
        {
            var baseName = $"Page {pages[i].PageNumber}";
            var sheetName = usedNames.Add(baseName) ? baseName : $"Page {i + 1}_{pages[i].PageNumber}";
            sb.AppendLine($"    <sheet name=\"{EscapeXml(sheetName)}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 2}\"/>");
        }
        sb.AppendLine("  </sheets>");
        sb.AppendLine("</workbook>");
        return sb.ToString();
    }

    private static string GenerateContentTypesXml(int sheetCount, List<int> drawingSheetIndices)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
        sb.AppendLine("  <Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
        sb.AppendLine("  <Default Extension=\"xml\" ContentType=\"application/xml\"/>");
        if (drawingSheetIndices.Count > 0)
        {
            sb.AppendLine("  <Default Extension=\"png\" ContentType=\"image/png\"/>");
        }
        sb.AppendLine("  <Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
        sb.AppendLine("  <Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
        for (int i = 0; i < sheetCount; i++)
        {
            sb.AppendLine($"  <Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        }
        foreach (int sheetNum in drawingSheetIndices)
        {
            sb.AppendLine($"  <Override PartName=\"/xl/drawings/drawing{sheetNum}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.drawing+xml\"/>");
        }
        sb.AppendLine("</Types>");
        return sb.ToString();
    }

    private static string GenerateStylesXml()
    {
        return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n" +
               "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">\n" +
               "  <fonts count=\"3\">\n" +
               "    <font><name val=\"Calibri\"/><sz val=\"11\"/></font>\n" +
               "    <font><b/><name val=\"Calibri\"/><sz val=\"11\"/></font>\n" +
               "    <font><strike/><name val=\"Calibri\"/><sz val=\"11\"/><color rgb=\"FFC00000\"/></font>\n" +
               "  </fonts>\n" +
               "  <fills count=\"4\">\n" +
               "    <fill><patternFill patternType=\"none\"/></fill>\n" +
               "    <fill><patternFill patternType=\"gray125\"/></fill>\n" +
               "    <fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFF2F2F2\"/></patternFill></fill>\n" +
               "    <fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFFEE2E2\"/></patternFill></fill>\n" +
               "  </fills>\n" +
               "  <borders count=\"2\">\n" +
               "    <border><left/><right/><top/><bottom/></border>\n" +
               "    <border><left style=\"thin\"><color rgb=\"FFD0D0D0\"/></left><right style=\"thin\"><color rgb=\"FFD0D0D0\"/></right><top style=\"thin\"><color rgb=\"FFD0D0D0\"/></top><bottom style=\"thin\"><color rgb=\"FFD0D0D0\"/></bottom></border>\n" +
               "  </borders>\n" +
               "  <cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>\n" +
               "  <cellXfs count=\"3\">\n" +
               "    <xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyFont=\"1\"/>\n" +
               "    <xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyFont=\"1\" applyFill=\"1\"/>\n" +
               "    <xf numFmtId=\"0\" fontId=\"2\" fillId=\"3\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyFont=\"1\" applyFill=\"1\"/>\n" +
               "  </cellXfs>\n" +
               "</styleSheet>";
    }

    private static string GenerateWorksheetXml(PdfPageContent page, bool excludeStruck, List<EmbeddedExcelImage> sheetImages)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");

        if (sheetImages.Count > 0)
        {
            var colWidths = sheetImages
                .GroupBy(i => i.ColIndex)
                .OrderBy(g => g.Key)
                .ToList();
            sb.AppendLine("  <cols>");
            foreach (var g in colWidths)
            {
                double w = g.Max(i => i.ColWidthChars);
                int colOneBased = g.Key + 1;
                sb.AppendLine($"    <col min=\"{colOneBased}\" max=\"{colOneBased}\" width=\"{w.ToString("F1", CultureInfo.InvariantCulture)}\" customWidth=\"1\"/>");
            }
            sb.AppendLine("  </cols>");
        }

        sb.AppendLine("  <sheetData>");

        var rowHeights = sheetImages
            .GroupBy(i => i.RowIndex)
            .ToDictionary(g => g.Key, g => g.Max(i => i.RowHeightPt));

        var rows = page.TableRows ?? new List<List<string>>();
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            if (rowHeights.TryGetValue(r, out double ht))
            {
                sb.AppendLine($"    <row r=\"{r + 1}\" ht=\"{ht.ToString("F1", CultureInfo.InvariantCulture)}\" customHeight=\"1\">");
            }
            else
            {
                sb.AppendLine($"    <row r=\"{r + 1}\">");
            }

            for (int c = 0; c < row.Count; c++)
            {
                var text = row[c] ?? string.Empty;
                bool isStruck = text.Contains("~~");
                if (excludeStruck && isStruck)
                {
                    text = StruckSpanRegex.Replace(text, string.Empty).Trim();
                    isStruck = false;
                }

                int styleId = (r == 0) ? 1 : (isStruck ? 2 : 0);
                string colLetter = GetExcelColumnName(c + 1);
                string cellRef = $"{colLetter}{r + 1}";

                // Clean out markdown ~~ for xlsx cell text
                var cleanText = text.Replace("~~", "").Trim();
                sb.AppendLine($"      <c r=\"{cellRef}\" t=\"inlineStr\" s=\"{styleId}\">");
                sb.AppendLine($"        <is><t>{EscapeXml(cleanText)}</t></is>");
                sb.AppendLine("      </c>");
            }
            sb.AppendLine("    </row>");
        }

        sb.AppendLine("  </sheetData>");
        if (sheetImages.Count > 0)
        {
            sb.AppendLine("  <drawing r:id=\"rId1\"/>");
        }
        sb.AppendLine("</worksheet>");
        return sb.ToString();
    }

    private static string GenerateWorksheetDrawingRelsXml(int sheetNum) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n" +
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n" +
        $"  <Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing\" Target=\"../drawings/drawing{sheetNum}.xml\"/>\n" +
        "</Relationships>";

    private static string GenerateDrawingImageRelsXml(List<EmbeddedExcelImage> imgs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
        for (int k = 0; k < imgs.Count; k++)
        {
            sb.AppendLine($"  <Relationship Id=\"rId{k + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"{EscapeXml(imgs[k].MediaRelativeTarget)}\"/>");
        }
        sb.AppendLine("</Relationships>");
        return sb.ToString();
    }

    private static string GenerateDrawingXml(List<EmbeddedExcelImage> imgs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<xdr:wsDr xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");
        for (int k = 0; k < imgs.Count; k++)
        {
            var im = imgs[k];
            sb.AppendLine("  <xdr:oneCellAnchor>");
            sb.AppendLine("    <xdr:from>");
            sb.AppendLine($"      <xdr:col>{im.ColIndex}</xdr:col>");
            sb.AppendLine("      <xdr:colOff>19050</xdr:colOff>");
            sb.AppendLine($"      <xdr:row>{im.RowIndex}</xdr:row>");
            sb.AppendLine("      <xdr:rowOff>19050</xdr:rowOff>");
            sb.AppendLine("    </xdr:from>");
            sb.AppendLine($"    <xdr:ext cx=\"{im.CxEmu}\" cy=\"{im.CyEmu}\"/>");
            sb.AppendLine("    <xdr:pic>");
            sb.AppendLine("      <xdr:nvPicPr>");
            sb.AppendLine($"        <xdr:cNvPr id=\"{k + 2}\" name=\"{EscapeXml(im.ImageId)}\"/>");
            sb.AppendLine("        <xdr:cNvPicPr><a:picLocks noChangeAspect=\"1\"/></xdr:cNvPicPr>");
            sb.AppendLine("      </xdr:nvPicPr>");
            sb.AppendLine("      <xdr:blipFill>");
            sb.AppendLine($"        <a:blip r:embed=\"rId{k + 1}\"/>");
            sb.AppendLine("        <a:stretch><a:fillRect/></a:stretch>");
            sb.AppendLine("      </xdr:blipFill>");
            sb.AppendLine("      <xdr:spPr>");
            sb.AppendLine($"        <a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"{im.CxEmu}\" cy=\"{im.CyEmu}\"/></a:xfrm>");
            sb.AppendLine("        <a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom>");
            sb.AppendLine("      </xdr:spPr>");
            sb.AppendLine("    </xdr:pic>");
            sb.AppendLine("    <xdr:clientData/>");
            sb.AppendLine("  </xdr:oneCellAnchor>");
        }
        sb.AppendLine("</xdr:wsDr>");
        return sb.ToString();
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, Encoding.UTF8);
        writer.Write(content);
    }

    private static void WriteBinaryZipEntry(ZipArchive zip, string entryName, byte[] data)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    private static string GetExcelColumnName(int columnNumber)
    {
        string columnName = "";
        while (columnNumber > 0)
        {
            int modulo = (columnNumber - 1) % 26;
            columnName = Convert.ToChar('A' + modulo) + columnName;
            columnNumber = (columnNumber - modulo) / 26;
        }
        return columnName;
    }

    private static string EscapeXml(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
    }
}
