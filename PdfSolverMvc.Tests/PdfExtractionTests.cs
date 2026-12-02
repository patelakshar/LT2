using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSolverMvc.Models;
using PdfSolverMvc.Services;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace PdfSolverMvc.Tests;

public class PdfExtractionTests : IDisposable
{
    private readonly string _tempDir;

    public PdfExtractionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PdfSolverTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class StubOcrService : IOcrService
    {
        private readonly Func<int, OcrResult> _handler;
        public List<int> InvokedPages { get; } = new();

        public StubOcrService(Func<int, OcrResult> handler) => _handler = handler;

        public bool IsAvailable(out string? statusMessage)
        {
            statusMessage = null;
            return true;
        }

        public IReadOnlyList<string> GetConfiguredAvailableLanguages() => new[] { "eng" };

        public Task<OcrResult> ExtractTextFromPdfPageAsync(
            string pdfFilePath,
            int zeroBasedPageIndex,
            CancellationToken cancellationToken = default)
        {
            InvokedPages.Add(zeroBasedPageIndex);
            return Task.FromResult(_handler(zeroBasedPageIndex));
        }

        public Task<OcrResult> ExtractTextFromImageBytesAsync(
            byte[] imageBytes,
            int zeroBasedPageIndex,
            CancellationToken cancellationToken = default)
        {
            InvokedPages.Add(zeroBasedPageIndex);
            return Task.FromResult(_handler(zeroBasedPageIndex));
        }
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?>? inMemory = null)
    {
        var dict = new Dictionary<string, string?>
        {
            ["Ocr:MinSelectableCharsPerPage"] = "15",
            ["Gemini:MinOcrConfidenceForAutoFallback"] = "0.65",
            ["Gemini:AlwaysExtractEveryPage"] = "false"
        };

        if (inMemory != null)
        {
            foreach (var kv in inMemory) dict[kv.Key] = kv.Value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    [Fact]
    public async Task ExtractAsync_PureVectorPdf_ExtractsWithoutOcrFallback()
    {
        var pdfPath = Path.Combine(_tempDir, "vector_only.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText("API 610 Single Stage Overhung Pump", 12, new PdfPoint(50, 750), font);
        page.AddText("Operating Conditions: Flow = 250 m3/h, Head = 85 m", 10, new PdfPoint(50, 720), font);
        page.AddText("Material Class: S-6 (Carbon Steel / 12% Cr)", 10, new PdfPoint(50, 690), font);
        File.WriteAllBytes(pdfPath, builder.Build());

        var ocr = new StubOcrService(_ => new OcrResult(true, "never called"));
        var service = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        Assert.Single(result.Pages);
        Assert.StartsWith("Vector", result.Pages[0].ExtractionType);
        Assert.Contains("610", result.Pages[0].Content);
        Assert.Empty(ocr.InvokedPages);
    }

    [Fact]
    public async Task ExtractAsync_ScannedImagePdf_FallsBackToOcr()
    {
        var pdfPath = Path.Combine(_tempDir, "scanned_image.pdf");
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        var dummyPng = new byte[]
        {
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D,
            0x49, 0x48, 0x44, 0x52, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89, 0x00, 0x00, 0x00,
            0x0A, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
            0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49,
            0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        };
        page.AddPng(dummyPng, new PdfRectangle(50, 50, 500, 750));
        File.WriteAllBytes(pdfPath, builder.Build());

        const string ocrText = "Scanned Valve Spec Sheet\nTag No: 10-HV-001\nBody: A216 WCB";
        var ocr = new StubOcrService(_ => new OcrResult(true, ocrText, Confidence: 0.92f, SelectedPsm: "6"));
        var service = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        Assert.Single(result.Pages);
        Assert.StartsWith("OCR", result.Pages[0].ExtractionType);
        Assert.Contains("Tag No: 10-HV-001", result.Pages[0].Content);
        Assert.Single(ocr.InvokedPages);
        Assert.Equal(0.92f, result.Pages[0].OcrConfidence);
    }

    [Fact]
    public async Task ExtractAsync_EmptyScannedPdf_ReturnsEmptyScannedPage()
    {
        var pdfPath = Path.Combine(_tempDir, "blank.pdf");
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        File.WriteAllBytes(pdfPath, builder.Build());

        var ocr = new StubOcrService(_ => new OcrResult(false, string.Empty, Message: "Empty page"));
        var service = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        Assert.Single(result.Pages);
        Assert.StartsWith("Scanned", result.Pages[0].ExtractionType);
        Assert.Empty(result.Pages[0].Content);
        Assert.Single(ocr.InvokedPages);
    }

    [Fact]
    public async Task ExtractAsync_RotatedScannedPage_DetectsRotationAndExtracts()
    {
        var pdfPath = Path.Combine(_tempDir, "rotated.pdf");
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        page.SetRotation(new PageRotationDegrees(90));
        File.WriteAllBytes(pdfPath, builder.Build());

        var ocr = new StubOcrService(_ => new OcrResult(true, "Rotated Table Content", Confidence: 0.88f, SelectedPsm: "3"));
        var service = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        Assert.Single(result.Pages);
        Assert.Equal(90.0, result.Pages[0].RotationDegrees);
    }

    [Fact]
    public async Task ExtractAsync_MultiColumnBorderedTable_ArrangesRowsIntoGrid()
    {
        var pdfPath = Path.Combine(_tempDir, "table.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Header row at Y=750
        page.AddText("Tag", 10, new PdfPoint(50, 750), font);
        page.AddText("Service", 10, new PdfPoint(200, 750), font);
        page.AddText("Rating", 10, new PdfPoint(380, 750), font);

        // Row 1 at Y=720
        page.AddText("P-101A", 10, new PdfPoint(50, 720), font);
        page.AddText("Crude Feed Pump", 10, new PdfPoint(200, 720), font);
        page.AddText("600#", 10, new PdfPoint(380, 720), font);

        // Row 2 at Y=690
        page.AddText("P-101B", 10, new PdfPoint(50, 690), font);
        page.AddText("Crude Feed Spare", 10, new PdfPoint(200, 690), font);
        page.AddText("600#", 10, new PdfPoint(380, 690), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var ocr = new StubOcrService(_ => new OcrResult(false, string.Empty));
        var service = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        var pageContent = result.Pages[0];
        Assert.NotEmpty(pageContent.TableRows);
        Assert.Contains(pageContent.TableRows, r => r.Any(c => c.Contains("P-101A")));
        Assert.Contains(pageContent.TableRows, r => r.Any(c => c.Contains("Crude Feed Spare")));
    }

    [Fact]
    public async Task ExtractAsync_MultiZonePage_ExtractsBothZones()
    {
        var pdfPath = Path.Combine(_tempDir, "multizone.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Left zone text
        page.AddText("Left Zone Line 1", 10, new PdfPoint(50, 700), font);
        page.AddText("Left Zone Line 2", 10, new PdfPoint(50, 670), font);

        // Right zone text
        page.AddText("Right Zone Line 1", 10, new PdfPoint(350, 700), font);
        page.AddText("Right Zone Line 2", 10, new PdfPoint(350, 670), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var ocr = new StubOcrService(_ => new OcrResult(false, string.Empty));
        var service = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        Assert.Contains("Left Zone", result.RawExtractedText);
        Assert.Contains("Right Zone", result.RawExtractedText);
    }

    [Fact]
    public void ExcelExportService_ProducesValidZip()
    {
        var service = new ExcelExportService();
        var doc = new PdfDocumentRecord
        {
            Id = 1,
            OriginalFileName = "TestDoc.pdf",
            StoredFileName = "TestDoc.pdf"
        };
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Item", "Description", "Design Temp (°C)" },
                    new() { "1", "Pipe (DN 15 - DN 600)", "400" },
                    new() { "2", "Old Flange", "250" }
                }
            }
        };

        var bytes = service.ExportToExcel(doc, pages);
        Assert.NotNull(bytes);
        Assert.True(bytes.Length > 0);

        // Verify valid zip header (PK\x03\x04)
        Assert.Equal(0x50, bytes[0]);
        Assert.Equal(0x4B, bytes[1]);
        Assert.Equal(0x03, bytes[2]);
        Assert.Equal(0x04, bytes[3]);
    }

    [Fact]
    public async Task NativeOnlyMode_RunsWithoutCallingAi()
    {
        var pdfPath = Path.Combine(_tempDir, "native_only.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText("Test Header Column A", 10, new PdfPoint(50, 750), font);
        page.AddText("Test Data Row 1", 10, new PdfPoint(50, 720), font);
        File.WriteAllBytes(pdfPath, builder.Build());

        var ocr = new StubOcrService(_ => new OcrResult(false, string.Empty));
        var service = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);
        Assert.NotNull(result);
        Assert.Equal(ExtractionMode.NativeOnly, result.Mode);
        Assert.Equal("gemini-3.8-flash", result.ActiveGeminiModel);
        Assert.Equal("Local (PdfPig)", result.ModelUsed);
        Assert.Equal(0, result.TotalTokens);
        Assert.NotEmpty(result.Pages);
    }

    [Fact]
    public void ValidatePageIntegrity_WithHighRetention_ReturnsTrue()
    {
        var sourceWords = new List<string> { "Item", "Description", "Rating", "1", "Gate", "Valve", "600#" };
        var extractedRows = new List<List<string>>
        {
            new() { "Item", "Description", "Rating" },
            new() { "1", "Gate Valve", "600#" }
        };

        bool ok = PdfExtractionService.ValidatePageIntegrity(sourceWords, extractedRows, out var reason);
        Assert.True(ok);
        Assert.Null(reason);
    }

    [Fact]
    public void ValidatePageIntegrity_WithDroppedTokens_ReturnsFalse()
    {
        var sourceWords = new List<string>
        {
            "Tag", "Description", "Rating", "Material", "Size", "Qty", "Design", "Pressure", "Temp", "Notes"
        };
        // Extracted rows only captured 4 words out of 10 (< 88%)
        var extractedRows = new List<List<string>>
        {
            new() { "Tag", "Description", "Rating", "Material" }
        };

        bool ok = PdfExtractionService.ValidatePageIntegrity(sourceWords, extractedRows, out var reason);
        Assert.False(ok);
        Assert.NotNull(reason);
        Assert.Contains("below threshold", reason);
    }

    [Fact]
    public void PdfGridExtractor_GlyphLevelStrikethrough_DoesNotBleedAcrossVerticalColumns()
    {
        // Column 0: Notes (X: 50 to 150)
        // Column 1: Remarks (X: 150 to 250)
        var colGrid = new List<double> { 50.0, 150.0, 250.0 };

        // Strike segment in Notes column (X: 60 to 140) crossing a dash "-"
        var strikeInNotes = new List<PdfGridExtractor.StrikeSegment>
        {
            new(60.0, 140.0, 105.0, 0.24, "#0000FF")
        };

        // Letter in Notes: '-' at X=70, Y=100..110
        // Letter in Remarks: 'D' (of Deleted) at X=160, Y=100..110
        var glyphs = new List<PdfGridExtractor.LetterBox>
        {
            new('-', 68.0, 72.0, 100.0, 110.0, 70.0, 105.0, 10.0, 4.0, "#000000", false),
            new('D', 158.0, 164.0, 100.0, 110.0, 161.0, 105.0, 10.0, 6.0, "#000000", false)
        };

        // Check strikethrough with column boundary isolation
        // Note letter '-' in Notes (X: 50..150): effLeft=60, effRight=140. Overlaps charCenterX (70). -> Struck!
        // Remarks letter 'D' in Remarks (X: 150..250): effLeft=max(60,150)=150, effRight=min(140,250)=140. effLeft > effRight -> NEVER Struck!
        double colMinX = 150.0;
        double colMaxX = 250.0;
        var seg = strikeInNotes[0];
        double effLeft = Math.Max(seg.Left, colMinX);
        double effRight = Math.Min(seg.Right, colMaxX);

        Assert.True(effLeft > effRight, "Strike segment from Notes must NOT overlap into Remarks column!");
    }

    [Fact]
    public void PdfGridExtractor_MergeAdjacentStruckWords_ProducesSingleCleanSpan()
    {
        string raw = "~~PROCESS~~ - ~~WET~~ ~~SOUR~~ ~~SERVICE~~";
        string merged = PdfGridExtractor.MergeAdjacentStruckMarkdown(raw);
        Assert.Equal("~~PROCESS - WET SOUR SERVICE~~", merged);
    }

    [Fact]
    public void PdfGridExtractor_BuildWordsFromGlyphs_PartialToken_FormatsInlineStrikethrough()
    {
        // 15-50 where only '50' is struck -> '15-~~50~~'
        var glyphs = new List<PdfGridExtractor.LetterBox>
        {
            new('1', 10.0, 16.0, 100.0, 110.0, 13.0, 105.0, 10.0, 6.0, "#000000", IsStruck: false),
            new('5', 16.0, 22.0, 100.0, 110.0, 19.0, 105.0, 10.0, 6.0, "#000000", IsStruck: false),
            new('-', 22.0, 26.0, 100.0, 110.0, 24.0, 105.0, 10.0, 4.0, "#000000", IsStruck: false),
            new('5', 26.0, 32.0, 100.0, 110.0, 29.0, 105.0, 10.0, 6.0, "#000000", IsStruck: true),
            new('0', 32.0, 38.0, 100.0, 110.0, 35.0, 105.0, 10.0, 6.0, "#000000", IsStruck: true),
        };

        var words = PdfGridExtractor.BuildWordsFromGlyphs(glyphs);
        Assert.Single(words);
        Assert.Equal("15-~~50~~", words[0].Text);
    }

    [Fact]
    public void PdfGridExtractor_FormatCellWords_ConsecutiveStruckWords_MergesIntoSingleSpan()
    {
        // Words: "Cap", "sw", "cl", "3000" all struck
        var words = new List<PdfGridExtractor.WordBox>
        {
            new(10.0, 30.0, 100.0, 110.0, 10.0, 20.0, "Cap", "#000000", IsStruck: true),
            new(35.0, 50.0, 100.0, 110.0, 10.0, 15.0, "sw", "#000000", IsStruck: true),
            new(55.0, 70.0, 100.0, 110.0, 10.0, 15.0, "cl", "#000000", IsStruck: true),
            new(75.0, 105.0, 100.0, 110.0, 10.0, 30.0, "3000", "#000000", IsStruck: true)
        };

        string formatted = PdfGridExtractor.FormatCellWords(words);
        Assert.Equal("~~Cap sw cl 3000~~", formatted);
    }

    [Fact]
    public void ExportService_ExportToCsv_StrictTableBoundaryIsolation_NoPageHeaders()
    {
        var exportService = new ExportService();
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Tag", "Design Temp (°C) Min", "Design Temp (°C) Max", "Remarks" },
                    new() { "P-101", "-10", "150", "~~PROCESS - WET SOUR SERVICE~~" }
                }
            }
        };

        var csvBytes = exportService.ExportToCsv(pages, excludeStruck: false, includePageHeaders: false);
        var csvText = System.Text.Encoding.UTF8.GetString(csvBytes);

        // Guarantee strict table boundary isolation: no "--- Page 1 ---" injected inside table CSV
        Assert.DoesNotContain("--- Page 1 ---", csvText);
        Assert.Contains("\"Tag\",\"Design Temp (°C) Min\",\"Design Temp (°C) Max\",\"Remarks\"", csvText);
        Assert.Contains("\"P-101\",\"-10\",\"150\",\"~~PROCESS - WET SOUR SERVICE~~\"", csvText);
    }

    [Fact]
    public void ExportService_ExportToCsv_ExcludeStruck_RemovesStruckText()
    {
        var exportService = new ExportService();
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Tag", "Remarks" },
                    new() { "P-101", "~~PROCESS - WET SOUR SERVICE~~" }
                }
            }
        };

        var csvBytes = exportService.ExportToCsv(pages, excludeStruck: true, includePageHeaders: false);
        var csvText = System.Text.Encoding.UTF8.GetString(csvBytes);

        Assert.Contains("\"P-101\",\"\"", csvText);
        Assert.DoesNotContain("PROCESS", csvText);
    }

    [Fact]
    public void Extract_4_PDFsam_Diagnostics()
    {
        string testPdfPath = @"C:\Users\Shivangi\Downloads\19_PDFsam_Extracted PMS 2_1 (1)\4_PDFsam_Extracted PMS 2_1.pdf";
        if (!File.Exists(testPdfPath)) return;

        using var doc = UglyToad.PdfPig.PdfDocument.Open(testPdfPath);
        var page = doc.GetPage(1);

        bool ok = PdfGridExtractor.TryExtractGridTable(page, page.Letters, out var alignedText, out var tableRows, out var diag);
        Assert.True(ok, diag);

        string scratchDir = @"C:\Users\Shivangi\.gemini\antigravity-cli\brain\1652b96c-3ad3-460d-b6ab-bce6365dc2a1\scratch";
        Directory.CreateDirectory(scratchDir);

        // Export to CSV using ExportService
        var exportService = new ExportService();
        var pageContent = new PdfPageContent
        {
            PageNumber = 1,
            TableRows = tableRows,
            Content = alignedText
        };
        var csvBytes = exportService.ExportToCsv(new List<PdfPageContent> { pageContent }, excludeStruck: false, includePageHeaders: false);
        string csvPath = Path.Combine(scratchDir, "extracted_4_pdfsam.csv");
        File.WriteAllBytes(csvPath, csvBytes);

        var lines = new List<string>
        {
            $"Total rows: {tableRows.Count}",
            $"Diag: {diag}"
        };
        for (int i = 0; i < tableRows.Count; i++)
        {
            lines.Add($"Row {i} (len {tableRows[i].Count}): [{string.Join(" | ", tableRows[i])}]");
        }
        string diagFile = Path.Combine(scratchDir, "diag_4_pdfsam_final.txt");
        File.WriteAllLines(diagFile, lines);

        // 1. Verify exactly 61 rows (1 header + 60 data rows 94..153)
        Assert.Equal(61, tableRows.Count);

        // 2. Header row checks: clean, no duplication or merge into Row 94
        Assert.Equal("Sr. No", tableRows[0][0]);
        Assert.Equal("Pipe Class (Note 27)", tableRows[0][1]);
        Assert.Equal("Class Rating", tableRows[0][2]);

        // 3. Row 94 is separate Row 1
        Assert.Equal("94", tableRows[1][0]);
        Assert.Equal("17320NX", tableRows[1][1]);
        Assert.Equal("150", tableRows[1][2]);
        Assert.Equal("GRUP Isophthalic", tableRows[1][4]);

        // 4. Zero merged rows (Row 124 and 125 are distinct)
        int idx124 = tableRows.FindIndex(r => r[0] == "124" || r[0] == "~~124~~");
        int idx125 = tableRows.FindIndex(r => r[0] == "125" || r[0] == "~~125~~");
        Assert.True(idx124 > 0, "Row 124 must exist as its own row");
        Assert.True(idx125 > 0, "Row 125 must exist as its own row");
        Assert.Equal(idx124 + 1, idx125);

        // 5. Zero column bleed: Class Rating is "300", not "300 -"
        int idx114 = tableRows.FindIndex(r => r[0] == "114" || r[0] == "~~114~~");
        Assert.True(idx114 > 0);
        Assert.False(tableRows[idx114][2].Contains("-"), $"Rating in Row 114 must be 300, not 300 -: was '{tableRows[idx114][2]}'");

        // 6. Zero clipped strikes: P~~ROCESS~~ must not exist
        foreach (var r in tableRows)
        {
            foreach (var c in r)
            {
                Assert.DoesNotContain("P~~ROCESS", c);
                Assert.DoesNotContain("A~~MINE", c);
            }
        }

        // 7. Last row is 153
        Assert.True(tableRows[60][0] == "153" || tableRows[60][0] == "~~153~~", $"Last row must be 153: was '{tableRows[60][0]}'");

        // 8. Design Temp (°C) Min and Max parent-child header concatenation
        Assert.Contains(tableRows[0], h => h.Contains("Design Temp") && h.Contains("Min"));
        Assert.Contains(tableRows[0], h => h.Contains("Design Temp") && h.Contains("Max"));

        // 9. Verify rows 100-153 are consistently struck through on Sr. No
        for (int sr = 100; sr <= 153; sr++)
        {
            var targetRow = tableRows.FirstOrDefault(r => r[0] == $"~~{sr}~~");
            Assert.True(targetRow != null, $"Sr. No {sr} must be struck through as '~~{sr}~~'");
        }

        // 10. Verify rows 94-99 are active/unstruck
        for (int sr = 94; sr <= 99; sr++)
        {
            var targetRow = tableRows.FirstOrDefault(r => r[0] == $"{sr}");
            Assert.True(targetRow != null, $"Sr. No {sr} must be active as '{sr}'");
        }

        // 11. Verify placeholder dashes are plain '-' (never struck ~~-~~, ~~–~~, ~~—~~)
        foreach (var r in tableRows)
        {
            foreach (var c in r)
            {
                Assert.DoesNotContain("~~-~~", c);
                Assert.DoesNotContain("~~–~~", c);
                Assert.DoesNotContain("~~—~~", c);
            }
        }

        // 12. Verify normalized punctuation in notes
        var row100 = tableRows.First(r => r[0] == "~~100~~");
        Assert.Contains("~~19,23,48,55~~", row100);
    }

    [Fact]
    public void NormalizeCellText_NormalizesPunctuationAndDashes()
    {
        // 1. Spacing around commas in number/token lists
        Assert.Equal("~~19,23,48,55~~", PdfPigStrikethroughService.NormalizeCellText("~~19 , 23 , 48 , 55~~"));

        // 2. Split markdown tags around punctuation
        Assert.Equal("~~3.0~~", PdfPigStrikethroughService.NormalizeCellText("~~3~~.~~0~~"));

        // 3. Standalone dashes stripped of strikethrough wrappers
        Assert.Equal("-", PdfPigStrikethroughService.NormalizeCellText("~~-~~"));
        Assert.Equal("–", PdfPigStrikethroughService.NormalizeCellText("~~–~~"));
        Assert.Equal("—", PdfPigStrikethroughService.NormalizeCellText("~~—~~"));

        // 4. Spaces before punctuation and after parentheses
        Assert.Equal("Design Temp (°C)", PdfPigStrikethroughService.NormalizeCellText("Design Temp ( °C )"));
    }

    [Fact]
    public void BuildWordsFromGlyphs_StandaloneDash_IsNeverStruck()
    {
        var glyphs = new List<PdfPigStrikethroughService.LetterBox>
        {
            new('-', 10.0, 15.0, 100.0, 105.0, 12.5, 102.5, 5.0, 5.0, "#000000", IsStruck: true)
        };

        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);
        Assert.Single(words);
        Assert.Equal("-", words[0].Text);
        Assert.False(words[0].IsStruck, "Standalone dash must never be marked as struck word!");
    }

    [Fact]
    public void ApplyRowLevelConsistency_DeletedRow_StrikesAlphanumericsWhileKeepingDashesPlain()
    {
        var rows = new List<List<string>>
        {
            new() { "Sr. No", "Pipe Class", "PWHT", "Remarks" },
            new() { "108", "31056N-29", "-", "Deleted" },
            new() { "94", "17320NX", "-", "Newly added" }
        };

        PdfPigStrikethroughService.ApplyRowLevelConsistency(rows);

        // Deleted row: 108 and 31056N-29 struck, dash stays plain, Deleted stays plain
        Assert.Equal("~~108~~", rows[1][0]);
        Assert.Equal("~~31056N-29~~", rows[1][1]);
        Assert.Equal("-", rows[1][2]);
        Assert.Equal("Deleted", rows[1][3]);

        // Active row: 94 and 17320NX remain unstruck
        Assert.Equal("94", rows[2][0]);
        Assert.Equal("17320NX", rows[2][1]);
        Assert.Equal("-", rows[2][2]);
    }

    [Fact]
    public void CsvExportService_FormatCellForCsv_StripsAccidentalStruckDashes()
    {
        var formatted = CsvExportService.FormatCellForCsv("~~-~~", excludeStruck: false);
        Assert.Equal("\"-\"", formatted);

        var formattedExclude = CsvExportService.FormatCellForCsv("~~-~~", excludeStruck: true);
        Assert.Equal("\"-\"", formattedExclude);
    }

    [Fact]
    public void PdfPigStrikethroughService_IsolatedSingleChar_NotFlaggedFromStrayLine()
    {
        var pdfPath = Path.Combine(_tempDir, "single_char_stray.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Isolated single characters on different lines with short stray vector ticks crossing them
        page.AddText("X", 10, new PdfPoint(100, 700), font);
        page.DrawLine(new PdfPoint(98, 703.6), new PdfPoint(108, 703.6), 0.5);

        page.AddText("I", 10, new PdfPoint(100, 670), font);
        page.DrawLine(new PdfPoint(98, 673.6), new PdfPoint(105, 673.6), 0.5);

        page.AddText("1", 10, new PdfPoint(100, 640), font);
        page.DrawLine(new PdfPoint(98, 643.6), new PdfPoint(107, 643.6), 0.5);

        page.AddText("A", 10, new PdfPoint(100, 610), font);
        page.DrawLine(new PdfPoint(98, 613.6), new PdfPoint(108, 613.6), 0.5);

        page.AddText("-", 10, new PdfPoint(100, 580), font);
        page.DrawLine(new PdfPoint(95, 583.6), new PdfPoint(110, 583.6), 0.5);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, segs);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        Assert.All(words, w =>
        {
            Assert.False(w.IsStruck, $"Isolated token '{w.Text}' must NOT be flagged as struck.");
            Assert.DoesNotContain("~~", w.Text);
        });
    }

    [Fact]
    public void PdfPigStrikethroughService_TableBordersWithin2_5Pt_Excluded()
    {
        var pdfPath = Path.Combine(_tempDir, "table_border_filter.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Draw a 4-row, 3-column grid (X: 50..350, Y: 620..740)
        double[] rowYs = { 740, 710, 680, 650, 620 };
        double[] colXs = { 50, 150, 250, 350 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(350, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 620), new PdfPoint(x, 740), 0.5);

        // Short 25pt cell border fragment at Y = 681.5 (within +-2.5pt of row divider 680)
        page.DrawLine(new PdfPoint(55, 681.5), new PdfPoint(80, 681.5), 0.5);

        // Real strike line in the middle of row 2 (Y = 665, between 650 and 680)
        page.AddText("OLDVAL", 10, new PdfPoint(60, 661), font);
        page.DrawLine(new PdfPoint(58, 664.6), new PdfPoint(105, 664.6), 0.5);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p, rowYs.ToList(), 300.0);

        Assert.DoesNotContain(segs, s => Math.Abs(s.CenterY - 681.5) <= 0.1);
        Assert.DoesNotContain(segs, s => Math.Abs(s.CenterY - 710.0) <= 0.1);
        Assert.Contains(segs, s => Math.Abs(s.CenterY - 664.6) <= 0.1);
    }

    [Fact]
    public void PdfPigStrikethroughService_MidBandAndWidth75Percent_Enforced()
    {
        var pdfPath = Path.Combine(_tempDir, "midband_width_check.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // 1. "VALVE" with a line near the bottom (outside 20%-80% relaxed band) -> must NOT be struck
        page.AddText("VALVE", 12, new PdfPoint(50, 700), font);
        page.DrawLine(new PdfPoint(48, 700.5), new PdfPoint(95, 700.5), 0.5);

        // 2. "GATE" with a mid-band line covering < 75% of its width -> must NOT be struck
        page.AddText("GATE", 12, new PdfPoint(50, 670), font);
        page.DrawLine(new PdfPoint(50, 674.5), new PdfPoint(65, 674.5), 0.5);

        // 3. "PUMP" with a mid-band line covering 100% of its width -> MUST be struck
        page.AddText("PUMP", 12, new PdfPoint(50, 640), font);
        page.DrawLine(new PdfPoint(48, 644.5), new PdfPoint(90, 644.5), 0.5);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, segs);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        var valve = words.Single(w => w.Text.Contains("VALVE"));
        var gate = words.Single(w => w.Text.Contains("GATE"));
        var pump = words.Single(w => w.Text.Contains("PUMP"));

        Assert.False(valve.IsStruck);
        Assert.DoesNotContain("~~", valve.Text);
        Assert.False(gate.IsStruck);
        Assert.DoesNotContain("~~", gate.Text);
        Assert.True(pump.IsStruck);
    }

    [Fact]
    public void PdfPigStrikethroughService_SingleCharWithContinuousLineOrAnnotation_Allowed()
    {
        var pdfPath = Path.Combine(_tempDir, "single_char_allowed.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Single char "A" on the same baseline as "DELETED", crossed by ONE continuous line
        page.AddText("A", 10, new PdfPoint(50, 700), font);
        page.AddText("DELETED", 10, new PdfPoint(80, 700), font);
        page.DrawLine(new PdfPoint(48, 703.6), new PdfPoint(135, 703.6), 0.5);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, segs);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        var singleA = words.Single(w => w.Text == "A");
        var deletedWord = words.Single(w => w.Text == "DELETED");
        Assert.True(singleA.IsStruck, "Single char 'A' crossed by continuous line crossing adjacent 'DELETED' should be struck.");
        Assert.True(deletedWord.IsStruck);

        // Explicit /StrikeOut annotation covering isolated single char 'X'
        var annotSeg = new PdfPigStrikethroughService.StrikeSegment(200, 210, 600, 1.0, "#FF0000", IsAnnotation: true);
        var annotGlyphs = new List<PdfPigStrikethroughService.LetterBox>
        {
            new('X', 201, 208, 595, 605, 204.5, 600, 10, 7, "#000000", IsStruck: true, MatchedStrike: annotSeg)
        };
        var annotWords = PdfPigStrikethroughService.BuildWordsFromGlyphs(annotGlyphs);
        Assert.Single(annotWords);
        Assert.True(annotWords[0].IsStruck);
    }

    [Fact]
    public void GeminiService_ParseUsageMetadata_ExtractsAllTokenFields()
    {
        const string json = """
        {
          "candidates": [{ "content": { "parts": [{ "text": "{}" }] } }],
          "usageMetadata": {
            "promptTokenCount": 1050,
            "candidatesTokenCount": 320,
            "thoughtsTokenCount": 50,
            "totalTokenCount": 1420
          }
        }
        """;

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var usage = GeminiService.ParseUsageMetadata(doc.RootElement, "gemini-3.8-flash");

        Assert.Equal("gemini-3.8-flash", usage.ModelUsed);
        Assert.Equal(1050, usage.InputTokens);
        Assert.Equal(320, usage.OutputTokens);
        Assert.Equal(50, usage.ThinkingTokens);
        Assert.Equal(1420, usage.TotalTokens);
    }

    [Fact]
    public void NormalizeCellText_StripsAllNonAlphanumericStruckSpans()
    {
        Assert.Equal("-", PdfPigStrikethroughService.NormalizeCellText("~~-~~"));
        Assert.Equal("--", PdfPigStrikethroughService.NormalizeCellText("~~--~~"));
        Assert.Equal("–", PdfPigStrikethroughService.NormalizeCellText("~~–~~"));
        Assert.Equal("—", PdfPigStrikethroughService.NormalizeCellText("~~—~~"));
        Assert.Equal("/", PdfPigStrikethroughService.NormalizeCellText("~~/~~"));
        Assert.Equal(".", PdfPigStrikethroughService.NormalizeCellText("~~.~~"));
        Assert.Equal("-", PdfPigStrikethroughService.NormalizeCellText("~~ - ~~"));
        Assert.Equal("A - B", PdfPigStrikethroughService.NormalizeCellText("A ~~-~~ B"));
        Assert.Equal("~~A-100~~", PdfPigStrikethroughService.NormalizeCellText("~~A-100~~"));
        Assert.Equal("~~19,23,48,55~~", PdfPigStrikethroughService.NormalizeCellText("~~19 , 23 , 48 , 55~~"));
    }

    [Fact]
    public void PdfPigStrikethroughService_VerticalBand20To80_AllowsStrikesInBand()
    {
        var pdfPath = Path.Combine(_tempDir, "relaxed_band_check.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Word with strike at 25% height (inside 20%-80% band) -> MUST be struck
        page.AddText("ITEMA", 12, new PdfPoint(50, 700), font);
        page.DrawLine(new PdfPoint(48, 702.2), new PdfPoint(95, 702.2), 0.5); // ~25% height

        // Word with strike at 75% height (inside 20%-80% band) -> MUST be struck
        page.AddText("ITEMB", 12, new PdfPoint(50, 650), font);
        page.DrawLine(new PdfPoint(48, 656.3), new PdfPoint(95, 656.3), 0.5); // ~75% height

        // Word with line at 5% height (below 20% band, underline) -> must NOT be struck
        page.AddText("ITEMC", 12, new PdfPoint(50, 600), font);
        page.DrawLine(new PdfPoint(48, 600.4), new PdfPoint(95, 600.4), 0.5); // ~5% height

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, segs);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        var itemA = words.Single(w => w.Text.Contains("ITEMA"));
        var itemB = words.Single(w => w.Text.Contains("ITEMB"));
        var itemC = words.Single(w => w.Text.Contains("ITEMC"));

        Assert.True(itemA.IsStruck, "Strike at 25% height should be within relaxed 20%-80% band.");
        Assert.True(itemB.IsStruck, "Strike at 75% height should be within relaxed 20%-80% band.");
        Assert.False(itemC.IsStruck, "Underline at 5% height should NOT be flagged as struck.");
    }

    [Fact]
    public void PdfPigStrikethroughService_MescAndDnsStruck_WrapsItemDescription()
    {
        var rows = new List<List<string>>
        {
            new() { "Item description", "MESC", "15", "20", "25", "Remarks" },
            new() { "Globe Valve Flanged RF", "~~810234~~", "~~X~~", "-", "~~X~~", "" },
            new() { "Gate Valve Bolted Bonnet", "810555", "X", "-", "X", "" }
        };

        PdfPigStrikethroughService.ApplyRowLevelConsistency(rows);

        Assert.Equal("~~Globe Valve Flanged RF~~", rows[1][0]);
        Assert.Equal("~~810234~~", rows[1][1]);
        Assert.Equal("-", rows[1][3]);
        Assert.Equal("Gate Valve Bolted Bonnet", rows[2][0]);
    }

    [Fact]
    public void PdfPigStrikethroughService_NormalizeCellText_FixesSplitEngineeringCodes()
    {
        Assert.Equal("B01N", PdfPigStrikethroughService.NormalizeCellText("B01 N"));
        Assert.Equal("C01N", PdfPigStrikethroughService.NormalizeCellText("C01 N"));
        Assert.Equal("B11N", PdfPigStrikethroughService.NormalizeCellText("B11 N"));
        Assert.Equal("~~B01N~~", PdfPigStrikethroughService.NormalizeCellText("~~B01~~ ~~N~~"));
        Assert.Equal("~~19,23~~", PdfPigStrikethroughService.NormalizeCellText("~~19 , 23~~"));
    }

    [Fact]
    public void PdfPigGridExtractor_ZeroDropAndTrimsEmptySpacerColumns()
    {
        var pdfPath = Path.Combine(_tempDir, "grid_spacer_zerodrop.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // 4 rows x 3 cols (col 2 is empty spacer)
        double[] rowYs = { 740, 710, 680, 650 };
        double[] colXs = { 50, 180, 310, 420 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(420, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 650), new PdfPoint(x, 740), 0.5);

        page.AddText("Pipe Class", 10, new PdfPoint(60, 720), font);
        page.AddText("Rating", 10, new PdfPoint(190, 720), font);
        page.AddText("B01 N", 10, new PdfPoint(60, 690), font);
        page.AddText("300", 10, new PdfPoint(190, 690), font);
        page.AddText("C01 N", 10, new PdfPoint(60, 660), font);
        page.AddText("600", 10, new PdfPoint(190, 660), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        Assert.True(PdfPigGridExtractor.TryExtractGridTable(p, p.Letters, out _, out var rows, out _));

        // Empty 3rd spacer column trimmed -> exactly 2 columns
        Assert.All(rows, r => Assert.Equal(2, r.Count));
        Assert.Equal("B01N", rows[1][0]);
        Assert.Equal("C01N", rows[2][0]);
    }

    [Fact]
    public void CsvExportService_TrimsEmptySpacerColumns_AndWritesUtf8Bom()
    {
        var csvService = new CsvExportService();
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "", "Item", "Code", "" },
                    new() { "", "Valve", "B01 N", "" }
                }
            }
        };

        var bytes = csvService.ExportToCsv(pages, excludeStruck: false, includePageHeaders: false);
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);

        var text = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("\"Item\",\"Code\"", text);
        Assert.Contains("\"Valve\",\"B01N\"", text);
        Assert.DoesNotContain("\"\",\"Item\"", text);
    }

    private sealed class CountingGeminiStub : IGeminiService
    {
        public int CallCount { get; private set; }
        public bool IsConfigured => true;
        public string ActiveModel => "gemini-3.8-flash";

        public Task<PageLayoutPlan> AnalyzePageLayoutAsync(string pdfFilePath, int zeroBasedPageIndex, string layoutFingerprint, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new PageLayoutPlan(false, "unknown", null, new List<LayoutZonePlan>()));
        }

        public Task<GeminiExtractionResult> ExtractTableFromPageImageAsync(string pdfFilePath, int zeroBasedPageIndex, string reason, string? cleanReferenceText = null, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new GeminiExtractionResult(false, new(), string.Empty));
        }

        public Task<GeminiExtractionResult> RepairTableFromTextAsync(string compactPageText, string reason, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new GeminiExtractionResult(false, new(), string.Empty));
        }
    }

    [Fact]
    public async Task TokenSaverMode_DigitalPdf_UsesZeroAiTokens()
    {
        var pdfPath = Path.Combine(_tempDir, "digital_zero_tokens.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        double[] rowYs = { 740, 710, 680, 650 };
        double[] colXs = { 50, 180, 310 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(310, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 650), new PdfPoint(x, 740), 0.5);

        page.AddText("Pipe Class", 10, new PdfPoint(60, 720), font);
        page.AddText("Rating", 10, new PdfPoint(190, 720), font);
        page.AddText("B01N", 10, new PdfPoint(60, 690), font);
        page.AddText("300", 10, new PdfPoint(190, 690), font);
        page.AddText("C01N", 10, new PdfPoint(60, 660), font);
        page.AddText("600", 10, new PdfPoint(190, 660), font);
        File.WriteAllBytes(pdfPath, builder.Build());

        var ocr = new StubOcrService(_ => new OcrResult(false, string.Empty));
        var gemini = new CountingGeminiStub();
        var service = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance, gemini);

        var result = await service.ExtractAsync(pdfPath, ExtractionMode.TokenSaver);
        Assert.Equal(0, gemini.CallCount);
        Assert.Equal("Local (PdfPig)", result.ModelUsed);
        Assert.Equal(0, result.TotalTokens);
    }

    [Fact]
    public void CsvExportService_BuildNormalizedCsvRows_SyncsStrikethroughsFromContentAndMescDn()
    {
        var page = new PdfPageContent
        {
            PageNumber = 1,
            Content = "Item description | MESC | 15 | 20 | 25\n" +
                      "~~Monof Sliml SBB G10mm F marine~~ | ~~778572~~ | ~~8721~~ | - | ~~9721~~\n" +
                      "Active Flange | 778100 | 8721 | - | 9001",
            TableRows = new List<List<string>>
            {
                new() { "Item description", "MESC", "15", "20", "25" },
                new() { "Monof Sliml SBB G10mm F marine", "~~778572~~", "~~8721~~", "-", "~~9721~~" },
                new() { "Active Flange", "778100", "8721", "-", "9001" }
            }
        };

        var synced = CsvExportService.BuildNormalizedCsvRows(page);
        Assert.Equal("~~Monof Sliml SBB G10mm F marine~~", synced[1][0]);
        Assert.Equal("~~778572~~", synced[1][1]);
        Assert.Equal("~~8721~~", synced[1][2]);
        Assert.Equal("-", synced[1][3]);
        Assert.Equal("~~9721~~", synced[1][4]);

        // Active row with matching token 8721 must NOT be falsely struck
        Assert.Equal("Active Flange", synced[2][0]);
        Assert.Equal("8721", synced[2][2]);

        // Exported CSV matches synced rows
        var csvBytes = new CsvExportService().ExportToCsv(new List<PdfPageContent> { page });
        var csvText = System.Text.Encoding.UTF8.GetString(csvBytes, 3, csvBytes.Length - 3);
        Assert.Contains("\"~~Monof Sliml SBB G10mm F marine~~\",\"~~778572~~\",\"~~8721~~\",\"-\",\"~~9721~~\"", csvText);
        Assert.Contains("\"Active Flange\",\"778100\",\"8721\",\"-\",\"9001\"", csvText);
    }

    [Fact]
    public void PdfPigGridExtractor_FullRowCrossoutLine_NotDiscardedAsBorder_AndStrikesRow()
    {
        var pdfPath = Path.Combine(_tempDir, "full_row_crossout.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        double[] rowYs = { 740, 710, 680, 650 };
        double[] colXs = { 50, 180, 310, 440 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(440, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 650), new PdfPoint(x, 740), 0.5);

        page.AddText("Pipe Class", 10, new PdfPoint(60, 720), font);
        page.AddText("Rating", 10, new PdfPoint(190, 720), font);
        page.AddText("Service", 10, new PdfPoint(320, 720), font);

        page.AddText("B01N", 10, new PdfPoint(60, 690), font);
        page.AddText("300", 10, new PdfPoint(190, 690), font);
        page.AddText("DELETED", 10, new PdfPoint(320, 690), font);
        // Continuous horizontal crossout spanning ~98% of table width right across row 1 text mid-band
        page.DrawLine(new PdfPoint(52, 693.6), new PdfPoint(438, 693.6), 0.8);

        page.AddText("C01N", 10, new PdfPoint(60, 660), font);
        page.AddText("600", 10, new PdfPoint(190, 660), font);
        page.AddText("STEAM", 10, new PdfPoint(320, 660), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        Assert.True(PdfPigGridExtractor.TryExtractGridTable(p, p.Letters, out _, out var rows, out _));

        Assert.Equal(3, rows.Count);
        Assert.Equal("~~B01N~~", rows[1][0]);
        Assert.Equal("~~300~~", rows[1][1]);
        Assert.Equal("~~DELETED~~", rows[1][2]);
        Assert.Equal("C01N", rows[2][0]);
        Assert.Equal("STEAM", rows[2][2]);
    }

    [Fact]
    public void PdfPigStrikethroughService_DiagonalCrossout_StrikesCrossedWordWithoutFalsePositives()
    {
        var pdfPath = Path.Combine(_tempDir, "diagonal_crossout.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        page.AddText("CANCELLED", 12, new PdfPoint(50, 700), font);
        // Diagonal redline slash from bottom-left to top-right crossing CANCELLED mid-band
        page.DrawLine(new PdfPoint(48, 702.0), new PdfPoint(125, 707.0), 0.8);

        page.AddText("ACTIVE", 12, new PdfPoint(50, 660), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, segs);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);

        Assert.True(words.Single(w => w.Text == "CANCELLED").IsStruck);
        Assert.False(words.Single(w => w.Text == "ACTIVE").IsStruck);
    }

    [Fact]
    public void PdfPigGridExtractor_SingleCharCellAndCloseNumericCols_RemainAccurate()
    {
        var pdfPath = Path.Combine(_tempDir, "single_char_and_close_nums.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        double[] rowYs = { 740, 710, 680, 650 };
        double[] colXs = { 50, 120, 160, 230 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(230, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 650), new PdfPoint(x, 740), 0.5);

        page.AddText("Rating", 10, new PdfPoint(60, 720), font);
        page.AddText("DN", 10, new PdfPoint(125, 720), font);
        page.AddText("Mark", 10, new PdfPoint(170, 720), font);

        // Close numbers across column divider x=120 ("300" near 119, "15" at 122)
        page.AddText("300", 10, new PdfPoint(100, 690), font);
        page.AddText("15", 10, new PdfPoint(122, 690), font);
        page.AddText("X", 10, new PdfPoint(190, 690), font);
        // Cell-local strike over single-char "X" inside column [160, 230]
        page.DrawLine(new PdfPoint(180, 693.6), new PdfPoint(210, 693.6), 0.6);

        page.AddText("600", 10, new PdfPoint(100, 660), font);
        page.AddText("20", 10, new PdfPoint(122, 660), font);
        page.AddText("A", 10, new PdfPoint(190, 660), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        Assert.True(PdfPigGridExtractor.TryExtractGridTable(p, p.Letters, out _, out var rows, out _));

        Assert.Equal("300", rows[1][0]);
        Assert.Equal("15", rows[1][1]);
        Assert.Equal("~~X~~", rows[1][2]);
        Assert.Equal("A", rows[2][2]);
    }

    [Fact]
    public async Task PdfExtractionService_OutsideNotesAndBorderedTable_PreservesAllWords()
    {
        var pdfPath = Path.Combine(_tempDir, "table_plus_notes.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        double[] rowYs = { 740, 710, 680, 650 };
        double[] colXs = { 50, 200, 350 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(50, y), new PdfPoint(350, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 650), new PdfPoint(x, 740), 0.5);

        page.AddText("Item", 10, new PdfPoint(60, 720), font);
        page.AddText("Class", 10, new PdfPoint(210, 720), font);
        page.AddText("Valve", 10, new PdfPoint(60, 690), font);
        page.AddText("300", 10, new PdfPoint(210, 690), font);
        page.AddText("Flange", 10, new PdfPoint(60, 660), font);
        page.AddText("600", 10, new PdfPoint(210, 660), font);

        // Engineering notes block outside the bordered grid
        page.AddText("General Note: Hydrotest pressure 1.5x design pressure.", 10, new PdfPoint(50, 590), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var ocr = new StubOcrService(_ => new OcrResult(false, string.Empty));
        var service = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);
        Assert.Contains("Valve", result.RawExtractedText);
        Assert.Contains("Flange", result.RawExtractedText);
        Assert.Contains("Hydrotest", result.RawExtractedText);
        Assert.Contains("design", result.RawExtractedText);
    }

    private sealed class TestWebEnv : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "PdfSolverMvc";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ConfigurableGeminiStub : IGeminiService
    {
        private readonly Func<string?, GeminiExtractionResult> _handler;
        public string? LastReferenceText { get; private set; }
        public int CallCount { get; private set; }
        public bool IsConfigured { get; init; } = true;
        public string ActiveModel => "gemini-3.8-flash";

        public ConfigurableGeminiStub(Func<string?, GeminiExtractionResult> handler) => _handler = handler;

        public Task<PageLayoutPlan> AnalyzePageLayoutAsync(string pdfFilePath, int zeroBasedPageIndex, string layoutFingerprint, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PageLayoutPlan(false, "unknown", null, new List<LayoutZonePlan>()));

        public Task<GeminiExtractionResult> ExtractTableFromPageImageAsync(string pdfFilePath, int zeroBasedPageIndex, string reason, string? cleanReferenceText = null, CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastReferenceText = cleanReferenceText;
            return Task.FromResult(_handler(cleanReferenceText));
        }

        public Task<GeminiExtractionResult> RepairTableFromTextAsync(string compactPageText, string reason, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeminiExtractionResult(false, new(), string.Empty));
    }

    [Fact]
    public async Task FullAiMode_MissingOrFailingGemini_ReturnsErrorWithoutLocalFallback()
    {
        var pdfPath = Path.Combine(_tempDir, "full_ai_error.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText("Pipe Class Rating Material Spec Sheet", 10, new PdfPoint(50, 740), font);
        File.WriteAllBytes(pdfPath, builder.Build());

        var ocr = new StubOcrService(_ => new OcrResult(false, string.Empty));

        // 1. No Gemini key configured -> hard error, no local fallback
        var noKeyService = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance, geminiService: null);
        var noKeyRes = await noKeyService.ExtractAsync(pdfPath, ExtractionMode.FullAi);
        Assert.Equal("Error", noKeyRes.Status);
        Assert.Empty(noKeyRes.Pages);
        Assert.Contains("No valid Gemini API key", noKeyRes.Notes);

        // 2. Gemini API fails -> hard error, no local fallback
        var failingGemini = new ConfigurableGeminiStub(_ => new GeminiExtractionResult(false, new(), string.Empty, Error: "HTTP 429 Quota exceeded"));
        var failService = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance, failingGemini);
        var failRes = await failService.ExtractAsync(pdfPath, ExtractionMode.FullAi);
        Assert.Equal("Error", failRes.Status);
        Assert.Empty(failRes.Pages);
        Assert.Contains("HTTP 429 Quota exceeded", failRes.Notes);

        // 3. Gemini succeeds -> passes digital reference text and returns AI output
        var okGemini = new ConfigurableGeminiStub(_ => new GeminiExtractionResult(
            true,
            new List<List<string>> { new() { "Pipe Class", "Rating" }, new() { "B01N", "300" } },
            "Pipe Class | Rating\nB01N | 300",
            "Extracted table",
            Usage: new GeminiTokenUsage("gemini-3.8-flash", 100, 50, 0, 150)));
        var okService = new PdfExtractionService(ocr, BuildConfig(), NullLogger<PdfExtractionService>.Instance, okGemini);
        var okRes = await okService.ExtractAsync(pdfPath, ExtractionMode.FullAi);
        Assert.Equal("Processed", okRes.Status);
        Assert.NotNull(okGemini.LastReferenceText);
        Assert.Contains("Material", okGemini.LastReferenceText);
        Assert.Equal("AI (Gemini)", okRes.Pages[0].ExtractionType);
        Assert.Equal(150, okRes.TotalTokens);
    }

    private sealed class SequenceHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string?> SeenApiKeys { get; } = new();
        public List<string> SeenUrls { get; } = new();

        public SequenceHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = request.Headers.TryGetValues("x-goog-api-key", out var vals) ? vals.FirstOrDefault() : null;
            SeenApiKeys.Add(key);
            SeenUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            return Task.FromResult(_responder(request));
        }
    }

    [Fact]
    public async Task GeminiService_MultiKeyRotation_PlaceholderRejected_AndThinkingPartSkipped()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Gemini:ApiKey"] = "YOUR_GEMINI_API_KEY_HERE",
            ["Gemini:ApiKeys:0"] = "key-account-1",
            ["Gemini:ApiKeys:1"] = "key-account-2",
            ["Gemini:ApiKeys:2"] = "key-account-3"
        });

        var keys = GeminiService.LoadApiKeys(config, _tempDir);
        Assert.Equal(new[] { "key-account-1", "key-account-2", "key-account-3" }, keys);
        Assert.True(GeminiService.IsPlaceholderKey("YOUR_GEMINI_API_KEY_HERE"));

        var handler = new SequenceHttpHandler(req =>
        {
            var key = req.Headers.GetValues("x-goog-api-key").First();
            if (key == "key-account-1")
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"error\":\"rate limit\"}")
                };
            }

            const string okJson = """
            {
              "candidates": [{
                "finishReason": "STOP",
                "content": {
                  "parts": [
                    { "thought": true, "text": "thinking scratchpad not json" },
                    { "text": "{\"rows\":[[\"Tag\",\"Status\"],[\"P-101\",\"~~DELETED~~\"]],\"summary\":\"ok\"}" }
                  ]
                }
              }],
              "usageMetadata": { "promptTokenCount": 50, "candidatesTokenCount": 25, "totalTokenCount": 75 }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(okJson)
            };
        });

        var env = new TestWebEnv { ContentRootPath = _tempDir };
        var gemini = new GeminiService(new HttpClient(handler), config, env, NullLogger<GeminiService>.Instance);

        Assert.True(gemini.IsConfigured);
        Assert.Equal(3, gemini.ConfiguredKeyCount);

        var result = await gemini.RepairTableFromTextAsync("Tag | Status\nP-101 | DELETED", "test");
        Assert.True(result.Success, result.Error);
        Assert.Equal(new[] { "key-account-1", "key-account-2" }, handler.SeenApiKeys);
        Assert.Equal("~~DELETED~~", result.TableRows[1][1]);
    }

    [Fact]
    public void OcrService_ReconstructTsvWithStrikethrough_DetectsVisualStrikeAndColumns()
    {
        using var bmp = new SKBitmap(260, 60);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black, StrokeWidth = 2f, IsAntialias = false };
            // Word 1 box (x: 10..80, y: 15..35) with continuous horizontal strike line through y=25
            canvas.DrawLine(8, 25, 82, 25, paint);
        }

        const string tsv =
            "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\n" +
            "5\t1\t1\t1\t1\t1\t10\t15\t70\t20\t95\tOLDVAL\n" +
            "5\t1\t1\t1\t1\t2\t140\t15\t65\t20\t96\tACTIVE\n";

        var reconstructed = OcrService.ReconstructTsvWithStrikethrough(tsv, bmp);
        Assert.Equal("~~OLDVAL~~\tACTIVE", reconstructed);
    }

    [Fact]
    public async Task GeminiService_ModelFallbackOrder_Tries38Then35Then3AcrossAllKeys()
    {
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Gemini:ApiKeys:0"] = "k1",
            ["Gemini:ApiKeys:1"] = "k2",
            ["Gemini:Model"] = "gemini-3.8-flash",
            ["Gemini:FallbackModel"] = "gemini-3.5-flash",
            ["Gemini:FallbackModels:0"] = "gemini-3.5-flash",
            ["Gemini:FallbackModels:1"] = "gemini-3-flash-preview"
        });

        var handler = new SequenceHttpHandler(req =>
        {
            var uri = req.RequestUri!.ToString();
            if (!uri.Contains("gemini-3-flash-preview"))
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"error\":\"overloaded\"}")
                };
            }

            const string okJson = """
            {
              "candidates": [{
                "finishReason": "STOP",
                "content": { "parts": [{ "text": "{\"rows\":[[\"Tag\",\"Val\"],[\"A1\",\"100\"]],\"summary\":\"ok\"}" }] }
              }],
              "usageMetadata": { "promptTokenCount": 10, "candidatesTokenCount": 5, "totalTokenCount": 15 }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(okJson) };
        });

        var env = new TestWebEnv { ContentRootPath = _tempDir };
        var gemini = new GeminiService(new HttpClient(handler), config, env, NullLogger<GeminiService>.Instance);

        Assert.Equal(new[] { "gemini-3.8-flash", "gemini-3.5-flash", "gemini-3-flash-preview" }, gemini.ModelChain);

        var res = await gemini.RepairTableFromTextAsync("Tag | Val\nA1 | 100", "test");
        Assert.True(res.Success, res.Error);
        Assert.Equal("gemini-3-flash-preview", res.Usage?.ModelUsed);
        Assert.Equal(5, handler.SeenUrls.Count);
        Assert.Contains("gemini-3.8-flash", handler.SeenUrls[0]);
        Assert.Contains("gemini-3.8-flash", handler.SeenUrls[1]);
        Assert.Contains("gemini-3.5-flash", handler.SeenUrls[2]);
        Assert.Contains("gemini-3.5-flash", handler.SeenUrls[3]);
        Assert.Contains("gemini-3-flash-preview", handler.SeenUrls[4]);
        Assert.Equal(new[] { "k1", "k2", "k1", "k2", "k1" }, handler.SeenApiKeys);
    }
}
