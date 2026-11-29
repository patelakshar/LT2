using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

/// <summary>
/// Dedicated ExportService for RFC 4180 compliant CSV and OpenXML Excel (.xlsx) exports.
/// Enforces strict table-boundary isolation (zero fake rows, zero injected '--- Page X ---' headers unless requested)
/// and handles struck-through cell options cleanly.
/// </summary>
public class ExportService
{
    private static readonly Regex StruckSpanRegex = new(@"~~(.*?)~~", RegexOptions.Compiled);

    /// <summary>
    /// Exports extracted PDF pages to clean RFC 4180 CSV format.
    /// Strict table-boundary isolation: NO injected '--- Page X ---' lines into table data by default.
    /// </summary>
    public byte[] ExportToCsv(
        List<PdfPageContent> pages,
        bool excludeStruck = false,
        bool includePageHeaders = false)
    {
        var sb = new StringBuilder();
        var cleanPages = pages ?? new List<PdfPageContent>();

        bool isFirstPage = true;
        foreach (var page in cleanPages)
        {
            if (includePageHeaders)
            {
                if (!isFirstPage) sb.AppendLine();
                sb.AppendLine($"\"--- Page {page.PageNumber} ---\"");
            }

            if (page.TableRows != null && page.TableRows.Count > 0)
            {
                foreach (var row in page.TableRows)
                {
                    if (row == null || row.Count == 0) continue;

                    var escapedCells = row.Select(cell =>
                    {
                        var text = cell ?? string.Empty;
                        if (excludeStruck)
                        {
                            text = StruckSpanRegex.Replace(text, string.Empty).Trim();
                        }
                        // RFC 4180 escape
                        return $"\"{text.Replace("\"", "\"\"")}\"";
                    });

                    sb.AppendLine(string.Join(",", escapedCells));
                }
            }
            else if (!string.IsNullOrWhiteSpace(page.Content))
            {
                var lines = page.Content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines)
                {
                    var cols = line.Split(" | ", StringSplitOptions.None);
                    var escapedCells = cols.Select(col =>
                    {
                        var text = col.Trim();
                        if (excludeStruck)
                        {
                            text = StruckSpanRegex.Replace(text, string.Empty).Trim();
                        }
                        return $"\"{text.Replace("\"", "\"\"")}\"";
                    });

                    sb.AppendLine(string.Join(",", escapedCells));
                }
            }

            isFirstPage = false;
        }

        return Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    }

    /// <summary>
    /// Exports extracted PDF pages to OpenXML Excel (.xlsx) format.
    /// </summary>
    public byte[] ExportToExcel(
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruck = false)
    {
        using var ms = new MemoryStream();
        CreateExcelFile(ms, document, pages, excludeStruck);
        return ms.ToArray();
    }

    private void CreateExcelFile(
        MemoryStream ms,
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruck)
    {
        var cleanPages = pages ?? new List<PdfPageContent>();
        if (cleanPages.Count == 0)
        {
            cleanPages = new List<PdfPageContent> { new() { PageNumber = 1, TableRows = new() } };
        }

        using var zip = new ZipArchive(ms, ZipArchiveMode.Create, true);

        WriteZipEntry(zip, "[Content_Types].xml", GenerateContentTypesXml(cleanPages.Count));
        WriteZipEntry(zip, "_rels/.rels", GenerateRootRelsXml());
        WriteZipEntry(zip, "xl/workbook.xml", GenerateWorkbookXml(cleanPages));
        WriteZipEntry(zip, "xl/_rels/workbook.xml.rels", GenerateWorkbookRelsXml(cleanPages.Count));
        WriteZipEntry(zip, "xl/styles.xml", GenerateStylesXml());

        for (int i = 0; i < cleanPages.Count; i++)
        {
            var p = cleanPages[i];
            var sheetXml = GenerateWorksheetXml(p, excludeStruck);
            WriteZipEntry(zip, $"xl/worksheets/sheet{i + 1}.xml", sheetXml);
        }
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
        for (int i = 0; i < sheetCount; i++)
        {
            sb.AppendLine($"  <Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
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
               "  <fills count=\"3\">\n" +
               "    <fill><patternFill patternType=\"none\"/></fill>\n" +
               "    <fill><patternFill patternType=\"gray125\"/></fill>\n" +
               "    <fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFF2F2F2\"/></patternFill></fill>\n" +
               "  </fills>\n" +
               "  <borders count=\"2\">\n" +
               "    <border><left/><right/><top/><bottom/></border>\n" +
               "    <border><left style=\"thin\"><color rgb=\"FFD0D0D0\"/></left><right style=\"thin\"><color rgb=\"FFD0D0D0\"/></right><top style=\"thin\"><color rgb=\"FFD0D0D0\"/></top><bottom style=\"thin\"><color rgb=\"FFD0D0D0\"/></bottom></border>\n" +
               "  </borders>\n" +
               "  <cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>\n" +
               "  <cellXfs count=\"3\">\n" +
               "    <xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyFont=\"1\"/>\n" +
               "    <xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyFont=\"1\" applyFill=\"1\"/>\n" +
               "    <xf numFmtId=\"0\" fontId=\"2\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyFont=\"1\"/>\n" +
               "  </cellXfs>\n" +
               "</styleSheet>";
    }

    private static string GenerateWorksheetXml(PdfPageContent page, bool excludeStruck)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
        sb.AppendLine("  <sheetData>");

        var rows = page.TableRows ?? new List<List<string>>();
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            sb.AppendLine($"    <row r=\"{r + 1}\">");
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
        sb.AppendLine("</worksheet>");
        return sb.ToString();
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, Encoding.UTF8);
        writer.Write(content);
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
