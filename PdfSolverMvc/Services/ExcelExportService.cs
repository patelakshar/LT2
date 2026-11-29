using System.IO.Compression;
using System.Text;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

/// <summary>
/// Zero-dependency OpenXML (.xlsx) export service for PDF extraction results.
/// Creates valid OpenXML workbooks with per-page worksheets and bold headers.
/// </summary>
public class ExcelExportService
{
    private readonly ExportService _exportService;

    public ExcelExportService(ExportService? exportService = null)
    {
        _exportService = exportService ?? new ExportService();
    }

    public byte[] ExportToExcel(PdfDocumentRecord document, List<PdfPageContent> pages, bool excludeStruckCells = false)
    {
        return _exportService.ExportToExcel(document, pages, excludeStruckCells);
    }

    private void CreateExcelFile(MemoryStream ms, PdfDocumentRecord document, List<PdfPageContent> pages)
    {
        var cleanPages = pages ?? new List<PdfPageContent>();
        if (cleanPages.Count == 0)
        {
            cleanPages = new List<PdfPageContent> { new PdfPageContent { PageNumber = 1, TableRows = new() } };
        }

        using var zip = new ZipArchive(ms, ZipArchiveMode.Create, true);

        // 1. [Content_Types].xml
        WriteZipEntry(zip, "[Content_Types].xml", GenerateContentTypesXml(cleanPages.Count));

        // 2. _rels/.rels
        WriteZipEntry(zip, "_rels/.rels", GenerateRootRelsXml());

        // 3. xl/workbook.xml
        WriteZipEntry(zip, "xl/workbook.xml", GenerateWorkbookXml(cleanPages));

        // 4. xl/_rels/workbook.xml.rels
        WriteZipEntry(zip, "xl/_rels/workbook.xml.rels", GenerateWorkbookRelsXml(cleanPages.Count));

        // 5. xl/styles.xml
        WriteZipEntry(zip, "xl/styles.xml", GenerateStylesXml());

        // 6. xl/worksheets/sheet{i}.xml
        for (int i = 0; i < cleanPages.Count; i++)
        {
            var p = cleanPages[i];
            var sheetXml = GenerateWorksheetXml(p);
            WriteZipEntry(zip, $"xl/worksheets/sheet{i + 1}.xml", sheetXml);
        }
    }

    public static bool[][] ParseStruckCellsMask(string json)
    {
        return Array.Empty<bool[]>();
    }

    private static string GenerateRootRelsXml()
    {
        return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n" +
               "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n" +
               "  <Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>\n" +
               "</Relationships>";
    }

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
        for (int i = 0; i < pages.Count; i++)
        {
            sb.AppendLine($"    <sheet name=\"Page {pages[i].PageNumber}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 2}\"/>");
        }
        sb.AppendLine("  </sheets>");
        sb.AppendLine("</workbook>");
        return sb.ToString();
    }

    private static string GenerateContentTypesXml(int sheetCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
        sb.AppendLine("  <Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
        sb.AppendLine("  <Default Extension=\"xml\" ContentType=\"application/xml\"/>");
        sb.AppendLine("  <Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
        sb.AppendLine("  <Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
        for (int i = 1; i <= sheetCount; i++)
        {
            sb.AppendLine($"  <Override PartName=\"/xl/worksheets/sheet{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        }
        sb.AppendLine("</Types>");
        return sb.ToString();
    }

    private static string GenerateStylesXml()
    {
        // Style 0: Normal (Calibri 11)
        // Style 1: Bold Header (Calibri 11 Bold)
        // Style 2: Strikethrough (Red text #DC2626, Strike, Light Red fill #FEE2E2)
        return @"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<styleSheet xmlns=""http://schemas.openxmlformats.org/spreadsheetml/2006/main"">
  <fonts count=""3"">
    <font>
      <sz val=""11""/>
      <name val=""Calibri""/>
    </font>
    <font>
      <b/>
      <sz val=""11""/>
      <name val=""Calibri""/>
    </font>
    <font>
      <strike/>
      <color rgb=""FFDC2626""/>
      <sz val=""11""/>
      <name val=""Calibri""/>
    </font>
  </fonts>
  <fills count=""3"">
    <fill><patternFill patternType=""none""/></fill>
    <fill><patternFill patternType=""gray125""/></fill>
    <fill>
      <patternFill patternType=""solid"">
        <fgColor rgb=""FFFEE2E2""/>
        <bgColor indexed=""64""/>
      </patternFill>
    </fill>
  </fills>
  <borders count=""1"">
    <border><left/><right/><top/><bottom/></border>
  </borders>
  <cellStyleXfs count=""1"">
    <xf numFmtId=""0"" fontId=""0"" fillId=""0"" borderId=""0""/>
  </cellStyleXfs>
  <cellXfs count=""3"">
    <xf numFmtId=""0"" fontId=""0"" fillId=""0"" borderId=""0"" xfId=""0""/>
    <xf numFmtId=""0"" fontId=""1"" fillId=""0"" borderId=""0"" xfId=""0"" applyFont=""1""/>
    <xf numFmtId=""0"" fontId=""2"" fillId=""2"" borderId=""0"" xfId=""0"" applyFont=""1"" applyFill=""1""/>
  </cellXfs>
</styleSheet>";
    }

    private static string GenerateWorksheetXml(PdfPageContent page)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
        sb.AppendLine("  <sheetData>");

        var rows = page.TableRows ?? new List<List<string>>();
        int excelRowNum = 1;

        for (int rIdx = 0; rIdx < rows.Count; rIdx++)
        {
            var row = rows[rIdx];
            bool isHeader = (rIdx == 0);

            sb.AppendLine($"    <row r=\"{excelRowNum}\">");
            for (int cIdx = 0; cIdx < row.Count; cIdx++)
            {
                var cellVal = row[cIdx] ?? string.Empty;
                var cellRef = ColumnNumberToLetter(cIdx + 1) + excelRowNum;

                bool isStruck = cellVal.Trim().StartsWith("~~") && cellVal.Trim().EndsWith("~~") && cellVal.Trim().Length > 4;
                int styleId = isHeader ? 1 : (isStruck ? 2 : 0);
                var cleanVal = isStruck ? cellVal.Trim()[2..^2] : cellVal;

                sb.AppendLine($"      <c r=\"{cellRef}\" t=\"inlineStr\" s=\"{styleId}\">");
                sb.AppendLine($"        <is><t>{EscapeXml(cleanVal)}</t></is>");
                sb.AppendLine("      </c>");
            }
            sb.AppendLine("    </row>");
            excelRowNum++;
        }

        sb.AppendLine("  </sheetData>");
        sb.AppendLine("</worksheet>");
        return sb.ToString();
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }

    public static string ColumnNumberToLetter(int column)
    {
        string result = string.Empty;
        while (column > 0)
        {
            column--;
            result = (char)('A' + (column % 26)) + result;
            column /= 26;
        }
        return result;
    }

    private static string EscapeXml(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return text
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
    }
}
