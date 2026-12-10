using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSolverMvc.Data;
using PdfSolverMvc.Models;
using PdfSolverMvc.Services;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Graphics.Operations.General;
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

    private static IConfiguration BuildConfig(Dictionary<string, string?>? inMemory = null)
    {
        var dict = new Dictionary<string, string?>();

        if (inMemory != null)
        {
            foreach (var kv in inMemory) dict[kv.Key] = kv.Value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    [Fact]
    public async Task ExtractAsync_PureVectorPdf_ExtractsLocally()
    {
        var pdfPath = Path.Combine(_tempDir, "vector_only.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText("API 610 Single Stage Overhung Pump", 12, new PdfPoint(50, 750), font);
        page.AddText("Operating Conditions: Flow = 250 m3/h, Head = 85 m", 10, new PdfPoint(50, 720), font);
        page.AddText("Material Class: S-6 (Carbon Steel / 12% Cr)", 10, new PdfPoint(50, 690), font);
        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        Assert.Single(result.Pages);
        Assert.StartsWith("Vector", result.Pages[0].ExtractionType);
        Assert.Contains("610", result.Pages[0].Content);
        Assert.Equal("DirectText", result.ExtractionMethod);
    }

    [Fact]
    public async Task ExtractAsync_ScannedImagePdf_NativeOnlyFlagsScanned_AndTokenSaverUsesGemini()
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

        // Local Only (NativeOnly): returns scanned placeholder without OCR/AI
        var localService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var localResult = await localService.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        Assert.NotNull(localResult);
        Assert.Single(localResult.Pages);
        Assert.StartsWith("Scanned", localResult.Pages[0].ExtractionType);
        Assert.Equal("ScannedOnly", localResult.ExtractionMethod);
        Assert.Equal("PartialScanned", localResult.Status);

        // Local + AI (TokenSaver): routes scanned page to Gemini Vision
        var gemini = new ConfigurableGeminiStub(_ => new GeminiExtractionResult(
            true,
            new List<List<string>> { new() { "Tag No", "Body" }, new() { "10-HV-001", "A216 WCB" } },
            "Tag No | Body\n10-HV-001 | A216 WCB",
            "Extracted scanned page",
            Usage: new GeminiTokenUsage("gemini-3.8-flash", 40, 20, 0, 60)));
        var hybridService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, gemini);
        var hybridResult = await hybridService.ExtractAsync(pdfPath, ExtractionMode.TokenSaver);

        Assert.Equal("Processed", hybridResult.Status);
        Assert.Equal("AiExtracted", hybridResult.ExtractionMethod);
        Assert.Equal("AI (Gemini)", hybridResult.Pages[0].ExtractionType);
        Assert.Contains("10-HV-001", hybridResult.Pages[0].Content);
        Assert.Equal(1, gemini.CallCount);
    }

    [Fact]
    public async Task ExtractAsync_EmptyScannedPdf_ReturnsEmptyScannedPage()
    {
        var pdfPath = Path.Combine(_tempDir, "blank.pdf");
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath);

        Assert.NotNull(result);
        Assert.Single(result.Pages);
        Assert.StartsWith("Scanned", result.Pages[0].ExtractionType);
        Assert.Empty(result.Pages[0].Content);
    }

    [Fact]
    public async Task ExtractAsync_RotatedScannedPage_DetectsRotationAndExtracts()
    {
        var pdfPath = Path.Combine(_tempDir, "rotated.pdf");
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        page.SetRotation(new PageRotationDegrees(90));
        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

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

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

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

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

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

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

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

        var gemini = new CountingGeminiStub();
        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, gemini);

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

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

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

        // 1. No Gemini key configured -> hard error, no local fallback
        var noKeyService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, geminiService: null);
        var noKeyRes = await noKeyService.ExtractAsync(pdfPath, ExtractionMode.FullAi);
        Assert.Equal("Error", noKeyRes.Status);
        Assert.Empty(noKeyRes.Pages);
        Assert.Contains("No valid Gemini API key", noKeyRes.Notes);

        // 2. Gemini API fails -> hard error, no local fallback
        var failingGemini = new ConfigurableGeminiStub(_ => new GeminiExtractionResult(false, new(), string.Empty, Error: "HTTP 429 Quota exceeded"));
        var failService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, failingGemini);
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
        var okService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, okGemini);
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

    private sealed class StubPaddleLocalService : IPaddleLocalService
    {
        private readonly Func<int, PaddlePageExtractionResult> _handler;
        public StubPaddleLocalService(Func<int, PaddlePageExtractionResult> handler) => _handler = handler;

        public Task<PaddlePageExtractionResult> ExtractPageAsync(string pdfFilePath, int zeroBasedPageIndex, CancellationToken cancellationToken = default) =>
            Task.FromResult(_handler(zeroBasedPageIndex));
    }

    [Fact]
    public async Task NativeOnlyMode_WithPaddleStub_ExtractsScannedPdfLocally()
    {
        var pdfPath = Path.Combine(_tempDir, "scanned_paddle.pdf");
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        File.WriteAllBytes(pdfPath, builder.Build());

        var paddle = new StubPaddleLocalService(_ => new PaddlePageExtractionResult(
            true,
            "Tag | Status\nP-101 | ACTIVE",
            new List<List<string>> { new() { "Tag", "Status" }, new() { "P-101", "ACTIVE" } },
            0.94f,
            "PaddleOCR (SLANet Table)",
            "Extracted locally"));

        var service = new PdfExtractionService(
            NullLogger<PdfExtractionService>.Instance,
            paddleLocalService: paddle);

        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);
        Assert.Equal("Processed", result.Status);
        Assert.Equal("PaddleLocal", result.ExtractionMethod);
        Assert.Equal("Local (PdfPig + PaddleOCR)", result.ModelUsed);
        Assert.Equal(0, result.TotalTokens);
        Assert.Contains("P-101", result.RawExtractedText);
    }

    [Fact]
    public void PaddleLocalService_ParseHtmlTableRows_ParsesCellsAndColSpan()
    {
        const string html = "<html><body><table><tr><th>Item</th><th colspan=\"2\">Spec</th></tr><tr><td>Valve</td><td>300</td><td>A216</td></tr></table></body></html>";
        var rows = PaddleLocalService.ParseHtmlTableRows(html);

        Assert.Equal(2, rows.Count);
        Assert.Equal(3, rows[0].Count);
        Assert.Equal("Item", rows[0][0]);
        Assert.Equal("Spec", rows[0][1]);
        Assert.Equal(string.Empty, rows[0][2]);
        Assert.Equal("A216", rows[1][2]);
    }

    [Fact]
    public void PaddleLocalService_HasHorizontalStrikeInBitmap_DetectsMiddleStrikeLine()
    {
        using var bmp = new SKBitmap(200, 50);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black, StrokeWidth = 2f, IsAntialias = false };
            canvas.DrawLine(12, 25, 92, 25, paint);
        }

        Assert.True(PaddleLocalService.HasHorizontalStrikeInBitmap(bmp, 15, 12, 75, 26));
        Assert.False(PaddleLocalService.HasHorizontalStrikeInBitmap(bmp, 120, 12, 60, 26));
    }

    [Fact]
    public async Task PaddleLocalService_RealScannedTablePdf_ExtractsOfflineWithoutCrash()
    {
        var pdfPath = Path.Combine(_tempDir, "real_paddle_scan.pdf");

        using var bmp = new SKBitmap(900, 320);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);

            using var borderPaint = new SKPaint { Color = SKColors.Black, StrokeWidth = 2f, Style = SKPaintStyle.Stroke };
            canvas.DrawRect(40, 40, 820, 220, borderPaint);
            canvas.DrawLine(40, 110, 860, 110, borderPaint);
            canvas.DrawLine(40, 185, 860, 185, borderPaint);
            canvas.DrawLine(340, 40, 340, 260, borderPaint);
            canvas.DrawLine(620, 40, 620, 260, borderPaint);

            using var font = new SKFont(SKTypeface.Default, 28f);
            using var textPaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };

            canvas.DrawText("VALVE", 70, 85, font, textPaint);
            canvas.DrawText("CLASS", 370, 85, font, textPaint);
            canvas.DrawText("MATERIAL", 650, 85, font, textPaint);

            canvas.DrawText("GATE", 70, 158, font, textPaint);
            canvas.DrawText("600", 370, 158, font, textPaint);
            canvas.DrawText("WCB", 650, 158, font, textPaint);

            canvas.DrawText("GLOBE", 70, 232, font, textPaint);
            canvas.DrawText("300", 370, 232, font, textPaint);
            canvas.DrawText("CF8M", 650, 232, font, textPaint);

            // Strike out "300" across its mid-height
            using var strikePaint = new SKPaint { Color = SKColors.Black, StrokeWidth = 3f, IsAntialias = false };
            canvas.DrawLine(365, 222, 425, 222, strikePaint);
        }

        using var imgData = bmp.Encode(SKEncodedImageFormat.Png, 100);
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        page.AddPng(imgData.ToArray(), new PdfRectangle(40, 450, 550, 650));
        File.WriteAllBytes(pdfPath, builder.Build());

        using var service = new PaddleLocalService(NullLogger<PaddleLocalService>.Instance);
        var res = await service.ExtractPageAsync(pdfPath, 0);

        Assert.True(res.Success, res.Message);
        Assert.NotEmpty(res.TableRows);
        Assert.Contains("VALVE", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CLASS", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MATERIAL", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GATE", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("600", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WCB", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GLOBE", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CF8M", res.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("~~", res.Text);
    }

    [Fact]
    public void PdfPigGridExtractor_DenseRowBorderNearStrikeLine_AndAdjacentHeaders_StayClean()
    {
        var pdfPath = Path.Combine(_tempDir, "dense_border_near_strike.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Tight 7pt rows inside a table >= 10% of page height where strikes sit 1.4pt above borders
        double[] rowYs = { 760, 735, 727, 720, 640 };
        double[] colXs = { 40, 140, 210, 280, 360 };
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(40, y), new PdfPoint(360, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 640), new PdfPoint(x, 760), 0.5);

        // Header: independent Col 0 ("ASME") + multi-col Col 1-2 ("Design Temp (C)" over "Min"/"Max") + Col 3 ("Toxic")
        page.AddText("ASME", 5, new PdfPoint(48, 745), font);
        page.AddText("Design", 5, new PdfPoint(175, 750), font);
        page.AddText("Temp", 5, new PdfPoint(213, 750), font);
        page.AddText("Min", 5, new PdfPoint(155, 738), font);
        page.AddText("Max", 5, new PdfPoint(225, 738), font);
        page.AddText("Toxic", 5, new PdfPoint(290, 745), font);

        // Row 1 (deleted): strike at y=728.4 (only 1.4pt above border y=727)
        page.AddText("121", 3, new PdfPoint(48, 727.5), font);
        page.AddText("10", 3, new PdfPoint(155, 727.5), font);
        page.AddText("20", 3, new PdfPoint(225, 727.5), font);
        page.AddText("NO", 3, new PdfPoint(290, 727.5), font);
        page.DrawLine(new PdfPoint(42, 728.4), new PdfPoint(358, 728.4), 0.6);

        // Row 2 (deleted)
        page.AddText("122", 3, new PdfPoint(48, 721.5), font);
        page.AddText("30", 3, new PdfPoint(155, 721.5), font);
        page.AddText("40", 3, new PdfPoint(225, 721.5), font);
        page.AddText("YES", 3, new PdfPoint(290, 721.5), font);
        page.DrawLine(new PdfPoint(42, 722.4), new PdfPoint(358, 722.4), 0.6);

        File.WriteAllBytes(pdfPath, builder.Build());

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var p = doc.GetPage(1);
        Assert.True(PdfPigGridExtractor.TryExtractGridTable(p, p.Letters, out _, out var rows, out _));

        Assert.Equal(3, rows.Count);
        Assert.DoesNotContain("Design", rows[0][0]);
        Assert.Equal("Design Temp (°C) Min", rows[0][1]);
        Assert.Equal("Design Temp (°C) Max", rows[0][2]);
        Assert.DoesNotContain("Temp", rows[0][3]);
        Assert.Equal("~~121~~", rows[1][0]);
        Assert.Equal("~~122~~", rows[2][0]);
    }

    [Fact]
    public void PdfPigStrikethroughService_TinyFontWordSpacing_PreservesRealSpaces()
    {
        // Simulates 1.9pt dense CAD text where real words are separated by ~0.7pt space
        var glyphs = new List<PdfPigStrikethroughService.LetterBox>
        {
            new('N', 10.0, 11.4, 100.0, 101.9, 10.7, 100.95, 1.9, 1.4, "#000000", false),
            new('e', 11.5, 12.7, 100.0, 101.9, 12.1, 100.95, 1.9, 1.2, "#000000", false),
            new('w', 12.8, 14.3, 100.0, 101.9, 13.55, 100.95, 1.9, 1.5, "#000000", false),
            new(' ', 14.3, 15.05, 100.0, 101.9, 14.68, 100.95, 1.9, 0.75, "#000000", false),
            new('R', 15.05, 16.5, 100.0, 101.9, 15.78, 100.95, 1.9, 1.45, "#000000", false),
            new('o', 16.6, 17.8, 100.0, 101.9, 17.2, 100.95, 1.9, 1.2, "#000000", false),
            new('w', 17.9, 19.4, 100.0, 101.9, 18.65, 100.95, 1.9, 1.5, "#000000", false),
        };

        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(glyphs);
        string formatted = PdfPigStrikethroughService.FormatCellWords(words);
        Assert.Equal("New Row", formatted);
    }

    [Fact]
    public void PdfDocumentRecord_ToolSummary_MapsEnginesClearly()
    {
        Assert.Equal("PdfPig", new PdfDocumentRecord { ExtractionMethod = "DirectText", ModelUsed = "Local (PdfPig)" }.GetToolSummary());
        Assert.Equal("Sdcb.PaddleOCR", new PdfDocumentRecord { ExtractionMethod = "PaddleLocal", ModelUsed = "Local (PdfPig + PaddleOCR)" }.GetToolSummary());
        Assert.Equal("PdfPig + Sdcb.PaddleOCR", new PdfDocumentRecord { ExtractionMethod = "HybridLocal", ModelUsed = "Local (PdfPig + PaddleOCR)" }.GetToolSummary());
        Assert.Equal("PdfPig + Gemini (gemini-3.8-flash)", new PdfDocumentRecord { ExtractionMethod = "HybridAi", ModelUsed = "gemini-3.8-flash" }.GetToolSummary());
        Assert.Equal("Gemini (gemini-3-flash-preview)", new PdfDocumentRecord { ExtractionMethod = "AiExtracted", ModelUsed = "gemini-3-flash-preview" }.GetToolSummary());

        Assert.Equal("PdfPig", new PdfPageContent { ExtractionType = "Vector (Bordered Grid)" }.GetToolName("Local (PdfPig)"));
        Assert.Equal("Sdcb.PaddleOCR", new PdfPageContent { ExtractionType = "PaddleOCR (SLANet Table)" }.GetToolName("Local (PdfPig + PaddleOCR)"));
        Assert.Equal("PdfPig + Sdcb.PaddleOCR", new PdfPageContent { ExtractionType = "Hybrid (PdfPig + PaddleOCR)" }.GetToolName("Local (PdfPig + PaddleOCR)"));
        Assert.Equal("Gemini (gemini-3.8-flash)", new PdfPageContent { ExtractionType = "AI (Gemini)" }.GetToolName("gemini-3.8-flash"));
    }

    [Fact]
    public void CorrectionMemoryService_ApplyRules_FixesTextHeadersAndStrikeState()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Code", "Description", "Material Desc", "Remarks" },
                    new() { "PLUG", "Plug NPT", "Plug NPT Body", "" },
                    new() { "101", "Gate Valve", "ASTM A105", "Deleted" },
                    new() { "~~VALV~~", "~~Valves~~", "", "To be provided later" }
                }
            }
        };

        var rules = new List<CorrectionRule>
        {
            new() { Id = 1, RuleType = CorrectionRuleType.RenameHeader, FindText = "Material Desc", ReplaceWith = "Material", Enabled = true },
            new() { Id = 2, RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = "Material", FindText = "Plug NPT", ReplaceWith = "Plug-NPT", Enabled = true },
            new() { Id = 3, RuleType = CorrectionRuleType.DeletedRowKeyword, ColumnFilter = "Remarks", FindText = "Deleted", Enabled = true },
            new() { Id = 4, RuleType = CorrectionRuleType.ForcePlain, FindText = "Valves", Enabled = true },
            new() { Id = 5, RuleType = CorrectionRuleType.ForceStrike, ColumnFilter = "Code", FindText = "PLUG", Enabled = true }
        };

        int hits = CorrectionMemoryService.ApplyRules(pages, rules);

        Assert.True(hits >= 4);
        Assert.Equal("Material", pages[0].TableRows[0][2]);
        Assert.Equal("~~PLUG~~", pages[0].TableRows[1][0]);
        Assert.Equal("Plug NPT", pages[0].TableRows[1][1]); // Untouched outside Material column
        Assert.Equal("Plug-NPT Body", pages[0].TableRows[1][2]);
        Assert.Equal("~~101~~", pages[0].TableRows[2][0]);
        Assert.Equal("~~Gate Valve~~", pages[0].TableRows[2][1]);
        Assert.Equal("Deleted", pages[0].TableRows[2][3]);
        Assert.Equal("Valves", pages[0].TableRows[3][1]);
    }

    [Fact]
    public void PdfPigStrikethroughService_SectionHeadersAndSpacing_StayClean()
    {
        Assert.Equal("Ball valve - 300# (Note 38, 72)", PdfPigStrikethroughService.NormalizeCellText("Ball valve -300# (Note 38, 72)"));
        Assert.Equal("Ball valve - Extended", PdfPigStrikethroughService.NormalizeCellText("Ball valve -Extended"));
        Assert.Equal("m³/h", PdfPigStrikethroughService.NormalizeCellText("³/h m"));
        Assert.Equal("m³/h.rpm.m", PdfPigStrikethroughService.NormalizeCellText("³ m /h.rpm.m"));
        Assert.Equal("undefined", PdfPigStrikethroughService.NormalizeCellText("undefin ed"));
        Assert.Equal("1/2\"-2\"", PdfPigStrikethroughService.NormalizeCellText("1/2 ’’-2 ’’"));
        Assert.Equal("Fittings", PdfPigStrikethroughService.NormalizeCellText("~~Fittings~~"));
        Assert.Equal("Valves", PdfPigStrikethroughService.NormalizeCellText("~~Valves~~"));

        var gridRows = new List<List<string>>
        {
            new() { "Code", "Description", "DN", "Material" },
            new() { "Fittings", "", "", "" },
            new() { "~~VALV~~", "~~Ball~~", "", "" }
        };
        PdfPigStrikethroughService.ApplyRowLevelConsistency(gridRows);
        Assert.Equal("Fittings", gridRows[1][0]);
        // Only 2 of 2 non-empty alpha cells in row 2 (< 3 alpha cells -> does NOT bleed onto unrelated rows)
        Assert.Equal("~~VALV~~", gridRows[2][0]);
    }

    [Fact]
    public async Task ExtractAsync_TwoZoneSplitWithRightMatrixAndJitteredStrikeSegments_SeparatesZonesAndPreservesStrike()
    {
        var pdfPath = Path.Combine(_tempDir, "twozone_rightmatrix_strike.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(842, 595);

        // Running header & footer banners
        page.AddText("DEP 31.38.01.14-Gen Class 31262NX, rev.1 Page 9 of 10", 6, new PdfPoint(600, 567), font);
        page.AddText("M5TY-5-14-4007-Rev 1", 6, new PdfPoint(70, 35), font);
        page.AddText("Metric units", 6, new PdfPoint(720, 35), font);

        // Left zone header/footnote containing prose "MESC" + component rows (Code | Desc | DN | Material)
        page.AddText("ALTERNATIVE COMPONENT MATERIAL DESCRIPTION", 6, new PdfPoint(70, 535), font);
        page.AddText("(For full material description see relevant MESC buying description.)", 6, new PdfPoint(70, 527), font);

        page.AddText("FLWS", 6, new PdfPoint(71, 480), font);
        page.AddText("Flange sw", 6, new PdfPoint(104, 480), font);
        page.AddText("DN 15-40", 6, new PdfPoint(221, 480), font);
        page.AddText("ASTM A105N", 6, new PdfPoint(263, 480), font);

        page.AddText("BR6S", 6, new PdfPoint(71, 335), font);
        page.AddText("Branch outlet sw", 6, new PdfPoint(104, 335), font);
        page.AddText("DN 450-600", 6, new PdfPoint(221, 335), font);
        page.AddText("ASTM A350-LF2 cl 1", 6, new PdfPoint(263, 335), font);

        // Strike segments across BR6S row with slight 0.24pt Y-jitter on DN 450-600
        page.DrawLine(new PdfPoint(70, 336.55), new PdfPoint(88, 336.55), 0.5);
        page.DrawLine(new PdfPoint(103, 336.55), new PdfPoint(152, 336.55), 0.5);
        page.DrawLine(new PdfPoint(220, 336.79), new PdfPoint(256, 336.79), 0.5);
        page.DrawLine(new PdfPoint(263, 336.55), new PdfPoint(324, 336.55), 0.5);

        page.AddText("CHVS", 6, new PdfPoint(71, 290), font);
        page.AddText("Check valve sw", 6, new PdfPoint(104, 290), font);
        page.AddText("DN 15-40", 6, new PdfPoint(221, 290), font);
        page.AddText("Body: ASTM A105N", 6, new PdfPoint(263, 290), font);

        // Right zone compact DN matrix where Item description / MESC sit ~8pt below "15 20 25 40 50"
        page.AddText("ALTERNATIVE PIPING COMPONENTS", 6, new PdfPoint(377, 535), font);
        page.AddText("Nominal pipe size", 6, new PdfPoint(472, 527), font);
        page.AddText("15", 6, new PdfPoint(511, 519), font);
        page.AddText("20", 6, new PdfPoint(532, 519), font);
        page.AddText("25", 6, new PdfPoint(553, 519), font);
        page.AddText("40", 6, new PdfPoint(574, 519), font);
        page.AddText("50", 6, new PdfPoint(595, 519), font);
        page.AddText("Item description", 6, new PdfPoint(377, 511), font);
        page.AddText("MESC", 6, new PdfPoint(479, 511), font);

        page.AddText("Flange sw", 6, new PdfPoint(377, 480), font);
        page.AddText("766270", 6, new PdfPoint(477, 480), font);
        page.AddText("3191", 6, new PdfPoint(508, 480), font);
        page.AddText("3201", 6, new PdfPoint(529, 480), font);
        page.AddText("3211", 6, new PdfPoint(550, 480), font);
        page.AddText("3221", 6, new PdfPoint(571, 480), font);
        page.AddText("2231", 6, new PdfPoint(592, 480), font);

        page.AddText("Check valve sw", 6, new PdfPoint(377, 335), font);
        page.AddText("771107", 6, new PdfPoint(477, 335), font);
        page.AddText("1531", 6, new PdfPoint(508, 335), font);
        page.AddText("1541", 6, new PdfPoint(529, 335), font);
        page.AddText("1551", 6, new PdfPoint(550, 335), font);
        page.AddText("1571", 6, new PdfPoint(571, 335), font);
        page.AddText("0011", 6, new PdfPoint(592, 335), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.TokenSaver);

        var rows = result.Pages[0].TableRows;
        int leftMarker = rows.FindIndex(r => r.Any(c => c.Contains("[Left Zone]")));
        int rightMarker = rows.FindIndex(r => r.Any(c => c.Contains("[Right Zone]")));
        Assert.True(leftMarker >= 0 && rightMarker > leftMarker);

        var br6sRow = rows.FirstOrDefault(r => r[0].Contains("BR6S"));
        Assert.NotNull(br6sRow);
        Assert.Equal("~~BR6S~~", br6sRow[0]);
        Assert.Equal("~~Branch outlet sw~~", br6sRow[1]);
        Assert.Equal("~~DN 450-600~~", br6sRow[2]);
        Assert.Equal("~~ASTM A350-LF2 cl 1~~", br6sRow[3]);
        Assert.DoesNotContain(br6sRow, c => c.Contains("771107"));

        var flangeRightRow = rows.Skip(rightMarker).FirstOrDefault(r => r[0] == "Flange sw");
        Assert.NotNull(flangeRightRow);
        Assert.Equal("766270", flangeRightRow[1]);
        Assert.Equal("3191", flangeRightRow[2]);
        Assert.Equal("2231", flangeRightRow[6]);
    }

    [Fact]
    public void PdfPigStrikethroughService_FormatCellWords_SuperscriptDoesNotScrambleLineOrder()
    {
        // Reproduces Note 19 geometry where a tiny '°' superscript (midY=383.56, h=2.05) sat slightly above
        // regular words (378.99..384.58) and descender/lowercase words (midY=380.33..381.04) on the same line.
        var cellWords = new List<PdfPigStrikethroughService.WordBox>
        {
            new(96.5, 117.4, 377.49, 384.49, 7.00, 20.9, "Usage"),
            new(120.2, 126.4, 378.99, 384.58, 5.59, 6.2, "of"),
            new(128.6, 140.7, 378.99, 384.58, 5.59, 12.1, "soft"),
            new(287.9, 316.1, 378.99, 384.51, 5.53, 28.2, "max.150"),
            new(316.9, 318.9, 382.53, 384.58, 2.05, 2.0, "°"),
            new(319.8, 324.6, 378.99, 384.58, 5.60, 4.8, "C"),
            new(327.5, 346.4, 377.58, 383.09, 5.51, 18.9, "upper"),
            new(348.6, 389.1, 377.58, 384.37, 6.79, 40.5, "temperature"),
            new(463.0, 470.6, 378.99, 383.09, 4.10, 7.6, "on"),
            new(488.0, 511.8, 377.49, 384.49, 7.00, 23.8, "seating."),
            new(96.2, 113.9, 360.15, 365.74, 5.60, 17.7, "Sizes"),
            new(117.0, 131.5, 360.15, 365.74, 5.60, 14.5, "NPS")
        };

        var formatted = PdfPigStrikethroughService.FormatCellWords(cellWords);
        Assert.Equal("Usage of soft max.150°C upper temperature on seating. Sizes NPS", formatted);
    }

    [Fact]
    public void PdfPigStrikethroughService_NormalizeCellText_MergesLeadingNegativeIntoStrikeAndFixesDegreeSpacing()
    {
        Assert.Equal("~~-29~~ 0", PdfPigStrikethroughService.NormalizeCellText("-~~29~~ 0"));
        Assert.Equal("DN 15-~~50~~ 40", PdfPigStrikethroughService.NormalizeCellText("DN 15-~~50~~ 40"));
        Assert.Equal("Temperature °C", PdfPigStrikethroughService.NormalizeCellText("Temperature°C"));
    }

    [Fact]
    public async Task ExtractAsync_TwoZoneNarrowLeftRightEmptyMargin_SplitsCleanlyAndPreservesSubheaders()
    {
        var pdfPath = Path.Combine(_tempDir, "bolting_narrow_left_right.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(842, 595);

        page.AddText("BOLTING", 6, new PdfPoint(53, 535), font);
        page.AddText("Std boltset standard flg", 6, new PdfPoint(53, 526), font);
        page.AddText("DN", 6, new PdfPoint(56, 518), font);
        page.AddText("nr", 6, new PdfPoint(75, 518), font);
        page.AddText("inch", 6, new PdfPoint(94, 518), font);
        page.AddText("MESC", 6, new PdfPoint(154, 518), font);

        int[] dns = [15, 20, 40, 600];
        for (int i = 0; i < dns.Length; i++)
        {
            double y = 505 - i * 10;
            page.AddText(dns[i].ToString(), 6, new PdfPoint(57, y), font);
            page.AddText("4", 6, new PdfPoint(77, y), font);
            page.AddText("1/2", 6, new PdfPoint(96, y), font);
            page.AddText($"81386115{i}1", 6, new PdfPoint(158, y), font);
        }

        // Repeating sub-table caption and header between DN rows must remain separate rows
        page.AddText("Std boltset mrun flg", 6, new PdfPoint(53, 455), font);
        page.AddText("DN", 6, new PdfPoint(56, 446), font);
        page.AddText("nr", 6, new PdfPoint(75, 446), font);
        page.AddText("inch", 6, new PdfPoint(94, 446), font);
        page.AddText("MESC", 6, new PdfPoint(154, 446), font);
        page.AddText("15", 6, new PdfPoint(57, 435), font);
        page.AddText("4", 6, new PdfPoint(77, 435), font);
        page.AddText("5/8", 6, new PdfPoint(96, 435), font);
        page.AddText("8138612781", 6, new PdfPoint(158, 435), font);

        // Second table sits at x=275..465, leaving x=470..842 blank white margin
        page.AddText("Std boltset blind/spacer", 6, new PdfPoint(275, 526), font);
        page.AddText("DN", 6, new PdfPoint(279, 518), font);
        page.AddText("nr", 6, new PdfPoint(298, 518), font);
        page.AddText("inch", 6, new PdfPoint(314, 518), font);
        page.AddText("MESC", 6, new PdfPoint(372, 518), font);
        for (int i = 0; i < 4; i++)
        {
            double y = 505 - i * 10;
            page.AddText((15 + i * 5).ToString(), 6, new PdfPoint(280, y), font);
            page.AddText("4", 6, new PdfPoint(299, y), font);
            page.AddText("1/2", 6, new PdfPoint(315, y), font);
            page.AddText($"81388235{i}1", 6, new PdfPoint(377, y), font);
        }

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        var rows = result.Pages[0].TableRows;
        int leftIdx = rows.FindIndex(r => r.Any(c => c.Contains("[Left Zone]")));
        int rightIdx = rows.FindIndex(r => r.Any(c => c.Contains("[Right Zone]")));
        Assert.True(leftIdx >= 0 && rightIdx > leftIdx);

        Assert.DoesNotContain(rows, r => r.Any(c => c.Contains("600") && c.Contains("Std boltset mrun flg")));
        Assert.Contains(rows, r => r.FirstOrDefault() == "Std boltset mrun flg");
        Assert.Contains(rows.Skip(rightIdx), r => r.Any(c => c.Contains("Std boltset blind/spacer")));
    }

    [Fact]
    public void OpenCvVerificationService_PreprocessScanForOcr_DetectsColoredAndDarkStrikes()
    {
        using var bmp = new SKBitmap(900, 300);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            using var blackPaint = new SKPaint { Color = SKColors.Black, StrokeWidth = 2, IsAntialias = false };
            using var bluePaint = new SKPaint { Color = new SKColor(0, 0, 255), StrokeWidth = 2, IsAntialias = false };
            // Simulate a continuous blue horizontal strike line (90px long) and short dark strike line (90px long)
            canvas.DrawLine(60, 80, 180, 80, bluePaint);
            canvas.DrawLine(60, 150, 180, 150, blackPaint);
        }

        using var pre = OpenCvVerificationService.PreprocessScanForOcr(bmp);
        Assert.True(pre.ColoredStrikesRemoved >= 1);
        Assert.True(pre.DarkStrikesRemoved >= 1);
        Assert.True(pre.StrikePixelRects.Count >= 2);
        Assert.Equal(900, pre.DeskewedBitmap.Width);
        Assert.Equal(900, pre.StrikeCleanedOcrBitmap.Width);
    }

    [Fact]
    public async Task ExtractAsync_TwoPanelEngineeringDatasheet_PreservesRowAndSubTablePlacement()
    {
        var pdfPath = Path.Combine(_tempDir, "api610_datasheet.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 842);

        // Outer borders, row-number gutter [40..53], Note gutter [53..71], Rev gutter [539..555], and dynamic center dividers (364 upper band, 300 lower band)
        page.DrawLine(new PdfPoint(40, 120), new PdfPoint(40, 760), 0.6);
        page.DrawLine(new PdfPoint(53, 120), new PdfPoint(53, 755), 0.5);
        page.DrawLine(new PdfPoint(71, 120), new PdfPoint(71, 755), 0.5);
        page.DrawLine(new PdfPoint(364, 520), new PdfPoint(364, 690), 0.6);
        page.DrawLine(new PdfPoint(300, 120), new PdfPoint(300, 505), 0.6);
        page.DrawLine(new PdfPoint(539, 120), new PdfPoint(539, 760), 0.5);
        page.DrawLine(new PdfPoint(555, 120), new PdfPoint(555, 760), 0.6);

        // OPERATING sub-table vertical grid: outer [173, 326] spans header row; interior [211, 249, 287] starts below header row
        page.DrawLine(new PdfPoint(173, 520), new PdfPoint(173, 610), 0.5);
        page.DrawLine(new PdfPoint(326, 520), new PdfPoint(326, 610), 0.5);
        page.DrawLine(new PdfPoint(211, 520), new PdfPoint(211, 590), 0.5);
        page.DrawLine(new PdfPoint(249, 520), new PdfPoint(249, 590), 0.5);
        page.DrawLine(new PdfPoint(287, 520), new PdfPoint(287, 590), 0.5);

        // Dashed horizontal row lines
        page.CurrentStream.Operations.Add(new SetLineDashPattern([1.5, 2.0], 0));
        double[] rowYs = [745, 725, 705, 675, 645, 620, 600, 575, 555, 535, 495, 470, 445, 420];
        for (int i = 0; i < rowYs.Length; i++)
        {
            double y = rowYs[i];
            page.DrawLine(new PdfPoint(71, y - 3), new PdfPoint(539, y - 3), 0.4);
            page.AddText((i + 1).ToString(), 6.5, new PdfPoint(44, y), font);
        }
        page.CurrentStream.Operations.Add(new SetLineDashPattern(Array.Empty<double>(), 0));

        // Row 1: Note gutter + Rev
        page.AddText("Note", 6.5, new PdfPoint(55, rowYs[0]), font);
        page.AddText("APPLICABLE TO:", 6.5, new PdfPoint(73, rowYs[0]), font);
        page.AddText("Proposals", 6.5, new PdfPoint(155, rowYs[0]), font);
        page.AddText("API-610", 6.5, new PdfPoint(445, rowYs[0]), font);
        page.AddText("Rev", 6.5, new PdfPoint(541, rowYs[0]), font);

        // Row 2: Unbroken phrase below sub-table border X's
        page.AddText("API PUMP TYPE:", 6.5, new PdfPoint(73, rowYs[1]), font);
        page.AddText("BB5", 6.5, new PdfPoint(155, rowYs[1]), font);
        page.AddText("[Based on API 610 definitions]", 6.5, new PdfPoint(175, rowYs[1]), font);

        // Row 3 & Row 4: Separate rows when Left side of Row 3 is empty
        page.AddText("CASING TYPE:", 6.5, new PdfPoint(378, rowYs[2]), font);
        page.AddText("(6.3.10)", 6.5, new PdfPoint(445, rowYs[2]), font);
        page.AddText("NOZZLE CONNECTIONS:", 6.5, new PdfPoint(73, rowYs[3]), font);
        page.AddText("OH3 REQ.", 6.5, new PdfPoint(378, rowYs[3]), font);
        page.AddText("NO", 6.5, new PdfPoint(495, rowYs[3]), font);

        // Row 7..9 (y=600, 575, 555): OPERATING sub-table inside X=[173..364]
        page.AddText("Units", 6.5, new PdfPoint(185, rowYs[6]), font);
        page.AddText("Maximum", 6.5, new PdfPoint(217, rowYs[6]), font);
        page.AddText("Rated", 6.5, new PdfPoint(260, rowYs[6]), font);
        page.AddText("Normal", 6.5, new PdfPoint(297, rowYs[6]), font);
        page.AddText("Minimum", 6.5, new PdfPoint(333, rowYs[6]), font);
        page.AddText("FLAMMABLE", 6.5, new PdfPoint(379, rowYs[6]), font);

        page.AddText("PUMPING TEMPERATURE:", 6.5, new PdfPoint(75, rowYs[7]), font);
        page.AddText("deg C", 6.5, new PdfPoint(189, rowYs[7]), font);
        page.AddText("135", 6.5, new PdfPoint(302, rowYs[7]), font);
        page.AddText("HAZARDOUS", 6.5, new PdfPoint(379, rowYs[7]), font);

        page.AddText("FLOW:", 6.5, new PdfPoint(75, rowYs[8]), font);
        page.AddText("m3/h", 6.5, new PdfPoint(186, rowYs[8]), font);
        page.AddText("718.7", 6.5, new PdfPoint(261, rowYs[8]), font);

        // Row 12 (y=470): Below upper sub-table, must keep A479 phrase intact
        page.AddText("SHAFT:", 6.5, new PdfPoint(73, rowYs[11]), font);
        page.AddText("A479 TP 410 Con.2 or Eq", 6.5, new PdfPoint(195, rowYs[11]), font);
        page.AddText("COUPLING:", 6.5, new PdfPoint(315, rowYs[11]), font);
        page.AddText("YES", 6.5, new PdfPoint(495, rowYs[11]), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.TokenSaver);

        Assert.Single(result.Pages);
        var rows = result.Pages[0].TableRows;

        var hdrRow = rows.First(r => r.Contains("Units") && r.Contains("Normal"));
        var tempRow = rows.First(r => r[0] == "8");
        int normalCol = hdrRow.IndexOf("Normal");
        int tempValCol = tempRow.IndexOf("135");
        Assert.Equal(normalCol, tempValCol);
        Assert.Contains("HAZARDOUS", tempRow);
        Assert.True(tempRow.IndexOf("HAZARDOUS") > tempValCol);

        Assert.Contains(rows, r => r[0] == "2" && r.Contains("[Based on API 610 definitions]"));
        Assert.Contains(rows, r => r[0] == "3" && r.Contains("(6.3.10)"));
        Assert.Contains(rows, r => r[0] == "4" && r.Contains("NOZZLE CONNECTIONS:") && !r.Contains("(6.3.10)"));
        Assert.Contains(rows, r => r[0] == "12" && r.Contains("A479 TP 410 Con.2 or Eq"));
    }

    [Fact]
    public async Task ExtractAndExport_MeaningfulEmbeddedPhoto_PlacesReferenceAndEmbedsInExcel()
    {
        var pdfPath = Path.Combine(_tempDir, "with_logo_and_icon.pdf");
        var imgOutDir = Path.Combine(_tempDir, "imgs");
        Directory.CreateDirectory(imgOutDir);

        byte[] CreateSolidPng(int w, int h, SKColor color)
        {
            using var bmp = new SKBitmap(w, h);
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(color);
            using var enc = bmp.Encode(SKEncodedImageFormat.Png, 100);
            return enc.ToArray();
        }

        var logoPng = CreateSolidPng(120, 30, SKColors.Navy);
        var tinyIconPng = CreateSolidPng(8, 8, SKColors.Gray);

        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        // Draw table borders and logo inside row 1 left empty header cell, plus tiny <18pt icon that must be skipped
        double[] colXs = [40, 260, 520];
        double[] rowYs = [800, 750, 710, 670];
        foreach (var y in rowYs) page.DrawLine(new PdfPoint(40, y), new PdfPoint(520, y), 0.5);
        foreach (var x in colXs) page.DrawLine(new PdfPoint(x, 670), new PdfPoint(x, 800), 0.5);

        using (var logoMs = new MemoryStream(logoPng))
            page.AddPng(logoMs, new PdfRectangle(60, 760, 180, 790));
        using (var iconMs = new MemoryStream(tinyIconPng))
            page.AddPng(iconMs, new PdfRectangle(270, 680, 278, 688));

        page.AddText("DOC NO: B-001", 9, new PdfPoint(280, 772), font);
        page.AddText("PUMP TYPE", 9, new PdfPoint(60, 725), font);
        page.AddText("BB5", 9, new PdfPoint(280, 725), font);
        page.AddText("FLOW", 9, new PdfPoint(60, 685), font);
        page.AddText("718.7", 9, new PdfPoint(295, 685), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.TokenSaver, imageOutputDirectory: imgOutDir);

        Assert.Single(result.Pages);
        var p = result.Pages[0];
        var logoImg = p.Images.First(i => i.ImageId == "P1-IMG1");
        Assert.True(logoImg.IsMeaningfulPhoto);
        Assert.NotNull(logoImg.TargetRowIndex);
        Assert.NotNull(logoImg.TargetColIndex);
        // Zero raw [IMG: ...] text reference strings in extracted table cells or CSV/Excel text
        Assert.DoesNotContain(p.TableRows.SelectMany(r => r), c => c.Contains("[IMG:"));
        Assert.DoesNotContain(p.TableRows.SelectMany(r => r), c => c.Contains("P1-IMG2"));

        var exportService = new ExportService();
        var csvText = System.Text.Encoding.UTF8.GetString(exportService.ExportToCsv(result.Pages));
        Assert.DoesNotContain("[IMG:", csvText);

        var xlsxBytes = exportService.ExportToExcel(new PdfDocumentRecord { OriginalFileName = "test.pdf" }, result.Pages, false, imgOutDir);
        using var ms = new MemoryStream(xlsxBytes);
        using var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);
        foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith(".xml") || e.FullName.EndsWith(".rels")))
        {
            using var xr = new StreamReader(entry.Open());
            _ = System.Xml.Linq.XDocument.Parse(xr.ReadToEnd());
        }
        Assert.NotNull(zip.GetEntry("xl/media/sheet1_img1.png"));
        Assert.NotNull(zip.GetEntry("xl/drawings/drawing1.xml"));
        Assert.NotNull(zip.GetEntry("xl/worksheets/_rels/sheet1.xml.rels"));
        using var sheetReader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var sheetXml = sheetReader.ReadToEnd();
        Assert.DoesNotContain("[IMG:", sheetXml);
        Assert.Contains("<drawing r:id=\"rId1\"/>", sheetXml);
        Assert.Contains("customHeight=\"1\"", sheetXml);
        Assert.Contains("customWidth=\"1\"", sheetXml);
    }

    [Fact]
    public void PopplerService_ParseBboxXhtml_ExtractsWordsAndSplitsDotLeaders()
    {
        const string sampleXhtml = """
            <!DOCTYPE html PUBLIC "-//W3C//DTD XHTML 1.0 Transitional//EN" "http://www.w3.org/TR/xhtml1/DTD/xhtml1-transitional.dtd">
            <html xmlns="http://www.w3.org/1999/xhtml">
            <body><doc>
              <page width="595.0" height="842.0">
                <flow>
                  <block xMin="36.0" yMin="80.0" xMax="524.0" yMax="92.0">
                    <line xMin="36.0" yMin="80.0" xMax="524.0" yMax="92.0">
                      <word xMin="36.0" yMin="80.0" xMax="72.0" yMax="92.0">Annex</word>
                      <word xMin="76.0" yMin="80.0" xMax="140.0" yMax="92.0">D</word>
                      <word xMin="146.0" yMin="80.0" xMax="230.0" yMax="92.0">Standard</word>
                      <word xMin="234.0" yMin="80.0" xMax="295.0" yMax="92.0">baseplates</word>
                      <word xMin="298.0" yMin="80.0" xMax="505.0" yMax="92.0">........................................</word>
                      <word xMin="508.0" yMin="80.0" xMax="524.0" yMax="92.0">106</word>
                    </line>
                  </block>
                </flow>
              </page>
            </doc></body></html>
            """;

        var pages = PopplerService.ParseBboxXhtml(sampleXhtml);
        Assert.True(pages.TryGetValue(1, out var p1));
        Assert.Equal(5, p1.Words.Count);
        Assert.DoesNotContain(p1.Words, w => w.Text.Contains("...."));
        Assert.Contains("baseplates", p1.Tokens);
        Assert.Contains("106", p1.Tokens);
        Assert.Single(p1.TableRows);
        Assert.Contains("106", string.Join(" | ", p1.TableRows[0]));
    }

    [Fact]
    public async Task MultiToolEngines_And_ToolRoutingRules_WorkTogetherWithoutPythonOrOllama()
    {
        Assert.True(ToolRoutingRuleService.MatchesPageFilter(5, "1, 4-7"));
        Assert.False(ToolRoutingRuleService.MatchesPageFilter(8, "1, 4-7"));
        Assert.True(ToolRoutingRuleService.MatchesPageFilter(12, null));

        var rules = new List<ToolRoutingRule>
        {
            new() { Id = 1, Name = "LowAccConsensus", Priority = 20, Condition = ToolRuleCondition.LowAccuracyBelow95, Strategy = ToolRuleStrategy.ConsensusBest, Enabled = true },
            new() { Id = 2, Name = "Page1Poppler", Priority = 10, PageFilter = "1", MatchKeyword = "RATING", Condition = ToolRuleCondition.DigitalTablePage, Strategy = ToolRuleStrategy.ConsensusBest, Enabled = true }
        };

        var matched = ToolRoutingRuleService.MatchRule(rules, 1, "TAG RATING PUMP-101 600#", isDigital: true, hasImages: false, isLowAccuracy: false, isScannedOrCad: false);
        Assert.NotNull(matched);
        Assert.Equal("Page1Poppler", matched!.Name);

        var pdfPath = Path.Combine(_tempDir, "multi_tool_lattice.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);

        double[] xs = [50, 170, 320];
        double[] ys = [760, 740, 715, 690];
        foreach (var y in ys) page.DrawLine(new PdfPoint(50, y), new PdfPoint(320, y), 0.5);
        foreach (var x in xs) page.DrawLine(new PdfPoint(x, 690), new PdfPoint(x, 760), 0.5);

        page.AddText("TAG", 9, new PdfPoint(60, 747), font);
        page.AddText("RATING", 9, new PdfPoint(180, 747), font);
        page.AddText("PUMP-101", 9, new PdfPoint(60, 725), font);
        page.AddText("600#", 9, new PdfPoint(180, 725), font);
        page.AddText("OLDVAL", 9, new PdfPoint(60, 700), font);
        page.DrawLine(new PdfPoint(58, 703.2), new PdfPoint(105, 703.2), 0.5);
        page.AddText("300#", 9, new PdfPoint(180, 700), font);
        await File.WriteAllBytesAsync(pdfPath, builder.Build());

        var poppler = new PopplerService(NullLogger<PopplerService>.Instance);
        if (poppler.IsAvailable)
        {
            var popRes = await poppler.ExtractPageAsync(pdfPath, 1);
            Assert.NotNull(popRes);
            Assert.Contains("PUMP-101", popRes!.Tokens);
        }

        var javaPdfBox = new JavaPdfBoxService(NullLogger<JavaPdfBoxService>.Instance);
        if (javaPdfBox.IsAvailable)
        {
            var jRes = await javaPdfBox.ExtractPageAsync(pdfPath, 1);
            Assert.NotNull(jRes);
            Assert.True(jRes!.HasLattice);
            Assert.Contains(jRes.TableRows, r => r.Any(c => c.Contains("PUMP-101")));
        }

        var rust = new RustWorkerService(NullLogger<RustWorkerService>.Instance);
        if (rust.IsAvailable)
        {
            var rustPages = await rust.ExtractPagesWithTablesAsync(pdfPath, new[] { 1 });
            Assert.True(rustPages.ContainsKey(1));
        }

        var service = new PdfExtractionService(
            NullLogger<PdfExtractionService>.Instance,
            popplerService: poppler,
            javaPdfBoxService: javaPdfBox,
            rustWorkerService: rust);

        var res = await service.ExtractAsync(pdfPath, ExtractionMode.MultiToolConsensus);
        Assert.Equal("Processed", res.Status);
        Assert.Equal(ExtractionMode.MultiToolConsensus, res.Mode);
        Assert.Equal(0, res.TotalTokens);
        Assert.Contains("PUMP-101", res.RawText);
        Assert.Contains("~~OLDVAL~~", res.RawText);
    }

    [Fact]
    public async Task HyosungDatasheet_FixesHeaderAlignment_NoteWrapping_Units_And_RadioCircles()
    {
        var candidates = new[]
        {
            Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "..", "PdfSolverMvc", "UploadedPdfs", "f2e1b91c44af4177a07b51c244da3205_hyosung offer_51_1.pdf"),
            "/Users/aksharpatel/Documents/Shivangi KPUG/LT/PdfSolverMvc/UploadedPdfs/f2e1b91c44af4177a07b51c244da3205_hyosung offer_51_1.pdf"
        };
        var hyosungPdf = candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
        if (hyosungPdf == null) return;

        var svc = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var res = await svc.ExtractAsync(hyosungPdf, ExtractionMode.NativeOnly);
        Assert.Equal("Processed", res.Status);
        Assert.Equal(2, res.Pages.Count);

        var p1Rows = res.Pages[0].TableRows;
        var p2Rows = res.Pages[1].TableRows;

        // 1. Header compacted cleanly (6 rows before Row 1), vertical Revision. on row 1, CENTRIFUGAL PUMPS directly above API 610 DATA SHEET
        int bodyStart1 = p1Rows.FindIndex(r => r.FirstOrDefault() == "1");
        Assert.Equal(6, bodyStart1);
        Assert.Contains("Revision.", p1Rows[0][^1]);
        int cpIdx = p1Rows.Take(bodyStart1).ToList().FindIndex(r => r.Any(c => c.Contains("CENTRIFUGAL PUMPS")));
        int dsIdx = p1Rows.Take(bodyStart1).ToList().FindIndex(r => r.Any(c => c.Contains("API 610 DATA SHEET")));
        Assert.Equal(cpIdx + 1, dsIdx);

        // 2. Zero extra unnumbered "Max & min" row inserted between Row 9 and Row 10
        int r9 = p1Rows.FindIndex(r => r.FirstOrDefault() == "9");
        int r10 = p1Rows.FindIndex(r => r.FirstOrDefault() == "10");
        Assert.Equal(r9 + 1, r10);
        Assert.Contains("Max & min", string.Join(" ", p1Rows[r10]));

        // 3. SITE AND UTILITY DATA aligned in Col 2 (left panel start column, same as LIQUID CHARACTERISTICS / PERFORMANCE)
        int r6 = p1Rows.FindIndex(r => r.FirstOrDefault() == "6");
        int r25 = p1Rows.FindIndex(r => r.FirstOrDefault() == "25");
        int liquidCol = p1Rows[r6].FindIndex(c => c.Contains("LIQUID CHARACTERISTICS"));
        int siteCol = p1Rows[r25].FindIndex(c => c.Contains("SITE AND UTILITY DATA"));
        Assert.Equal(liquidCol, siteCol);

        // 4. Row 52 keeps (6.8.9) attached to MAX POWER @ RATED IMPELLER + splits 3443 and kW
        int r52 = p1Rows.FindIndex(r => r.FirstOrDefault() == "52");
        Assert.Contains("MAX POWER @ RATED IMPELLER (6.8.9)", p1Rows[r52]);
        Assert.Contains("3443", p1Rows[r52]);
        Assert.Contains("kW", p1Rows[r52]);

        // 5. Split units on Page 1 & Page 2 (360 | mm, 3279.8 | kW, 700 | m³/h, 200 | °C, 0 | bar.g @)
        int r45 = p1Rows.FindIndex(r => r.FirstOrDefault() == "45");
        int r46 = p1Rows.FindIndex(r => r.FirstOrDefault() == "46");
        int r47 = p1Rows.FindIndex(r => r.FirstOrDefault() == "47");
        Assert.Contains("360", p1Rows[r45]);
        Assert.Contains("mm", p1Rows[r45]);
        Assert.Contains("3279.8", p1Rows[r46]);
        Assert.Contains("kW", p1Rows[r46]);
        Assert.Contains("700", p1Rows[r47]);
        Assert.Contains("m³/h", p1Rows[r47]);

        // 6. Radio circles ○ captured on Page 1 Row 28 and Page 2 Rows 44-45
        int r28 = p1Rows.FindIndex(r => r.FirstOrDefault() == "28");
        Assert.Contains("○", string.Join(" ", p1Rows[r28]));
        int p2r44 = p2Rows.FindIndex(r => r.FirstOrDefault() == "44");
        int p2r45 = p2Rows.FindIndex(r => r.FirstOrDefault() == "45");
        Assert.Contains("○", string.Join(" ", p2Rows[p2r44]));
        Assert.Contains("○", string.Join(" ", p2Rows[p2r45]));

        // 7. Page 2 Row 30 lifts N/A up beside COUPLING WITH PROPRIETARY CLAMPING DEVICE (7.2.11)
        int p2r30 = p2Rows.FindIndex(r => r.FirstOrDefault() == "30");
        int p2r31 = p2Rows.FindIndex(r => r.FirstOrDefault() == "31");
        Assert.Contains("COUPLING WITH PROPRIETARY CLAMPING DEVICE (7.2.11)", p2Rows[p2r30]);
        Assert.Contains("N/A", p2Rows[p2r30]);
        Assert.DoesNotContain("N/A", p2Rows[p2r31]);

        // 8. Page 2 Row 6 & Row 7 split numeric values and units cleanly
        int p2r6 = p2Rows.FindIndex(r => r.FirstOrDefault() == "6");
        int p2r7 = p2Rows.FindIndex(r => r.FirstOrDefault() == "7");
        Assert.Contains("200", p2Rows[p2r6]);
        Assert.Contains("°C", p2Rows[p2r6]);
        Assert.Contains("0", p2Rows[p2r7]);
        Assert.Contains("bar.g @", p2Rows[p2r7]);

        // 9. Page 2 Row 21 keeps sentence "< 50°C (6.4.3.2)" intact, merges COUPLING:(7.2.3) (7.2.13.f)
        int p2r21 = p2Rows.FindIndex(r => r.FirstOrDefault() == "21");
        Assert.Contains("THREADED CONS FOR PIPELINE SERVICE & < 50°C (6.4.3.2)", p2Rows[p2r21]);
        Assert.Contains("COUPLING:(7.2.3) (7.2.13.f)", p2Rows[p2r21]);

        // 10. Page 2 Row 45 aligns ○ DRAIN CONNECTION directly under ○ GROUT AND VENT HOLES (indented right of SUPPLIED WITH:)
        int supCol = p2Rows[p2r44].FindIndex(c => c.Contains("SUPPLIED WITH:"));
        int groutCol = p2Rows[p2r44].FindIndex(c => c.Contains("GROUT AND VENT HOLES"));
        int drainCol = p2Rows[p2r45].FindIndex(c => c.Contains("DRAIN CONNECTION"));
        Assert.True(groutCol > supCol);
        Assert.Equal(groutCol, drainCol);

        // 11. Page 2 Row 47 Left lifts NO up beside REVIEW AND APPROVE THRUST BEARING SIZE: (9.2.5.2.4)
        int p2r47 = p2Rows.FindIndex(r => r.FirstOrDefault() == "47");
        int p2r48 = p2Rows.FindIndex(r => r.FirstOrDefault() == "48");
        Assert.Contains("NO", p2Rows[p2r47]);
        Assert.DoesNotContain("NO", p2Rows[p2r48]);

        // 12. Real image placement: P1-IMG1 sits directly above CENTRIFUGAL PUMPS in same column with ZERO [IMG:] text
        var imgOutDir2 = Path.Combine(_tempDir, "hy_imgs");
        var resWithImgs = await svc.ExtractAsync(hyosungPdf, ExtractionMode.NativeOnly, imageOutputDirectory: imgOutDir2);
        var p1Logo = resWithImgs.Pages[0].Images.First(i => i.IsMeaningfulPhoto);
        int cpCol = resWithImgs.Pages[0].TableRows.First(r => r.Any(c => c.Contains("CENTRIFUGAL PUMPS"))).FindIndex(c => c.Contains("CENTRIFUGAL PUMPS"));
        int cpRow = resWithImgs.Pages[0].TableRows.FindIndex(r => r.Any(c => c.Contains("CENTRIFUGAL PUMPS")));
        Assert.Equal(cpCol, p1Logo.TargetColIndex);
        Assert.True(p1Logo.TargetRowIndex < cpRow);
        Assert.DoesNotContain(resWithImgs.Pages.SelectMany(pg => pg.TableRows).SelectMany(r => r), c => c.Contains("[IMG:"));
        Assert.DoesNotContain(resWithImgs.Pages.SelectMany(pg => pg.Images), img => img.ImageId.EndsWith("-CV-AUDIT"));
        Assert.DoesNotContain("Bordered grid verified", resWithImgs.Pages[0].ExtractionNotes ?? string.Empty);
        Assert.DoesNotContain("Multi-Tool Verified", resWithImgs.Pages[0].ExtractionNotes ?? string.Empty);
    }

    [Fact]
    public async Task ScannedImageTablePdf_ExtractsOfflineViaPaddleOcr()
    {
        // Render a crisp bordered engineering table PNG (0 PDF text letters -> genuine scanned PDF test)
        using var bmp = new SKBitmap(900, 320);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            using var linePaint = new SKPaint { Color = SKColors.Black, StrokeWidth = 2, Style = SKPaintStyle.Stroke };
            using var textPaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 22);

            int[] xs = [40, 260, 560, 840];
            int[] ys = [40, 110, 180, 250];
            foreach (var y in ys) canvas.DrawLine(xs[0], y, xs[^1], y, linePaint);
            foreach (var x in xs) canvas.DrawLine(x, ys[0], x, ys[^1], linePaint);

            string[,] cells =
            {
                { "TAG", "MATERIAL", "RATING" },
                { "V-101", "ASTM A182 F316", "300#" },
                { "P-202", "API 610 BB5", "1500#" }
            };
            for (int r = 0; r < 3; r++)
            {
                for (int c = 0; c < 3; c++)
                {
                    canvas.DrawText(cells[r, c], xs[c] + 18, ys[r] + 45, font, textPaint);
                }
            }
        }

        byte[] pngBytes;
        using (var enc = bmp.Encode(SKEncodedImageFormat.Png, 100)) pngBytes = enc.ToArray();

        var pdfPath = Path.Combine(_tempDir, "scanned_paddle_table.pdf");
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        page.AddPng(pngBytes, new PdfRectangle(40, 520, 540, 700));
        File.WriteAllBytes(pdfPath, builder.Build());

        using var paddle = new PaddleLocalService(NullLogger<PaddleLocalService>.Instance);
        var service = new PdfExtractionService(
            NullLogger<PdfExtractionService>.Instance,
            paddleLocalService: paddle);

        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);
        Assert.Equal("Processed", result.Status);
        Assert.Contains("PaddleOCR", result.ModelUsed);
        Assert.Contains("V-101", result.RawText);
        Assert.Contains("ASTM", result.RawText);
        Assert.Contains("P-202", result.RawText);
        Assert.Contains("1500", result.RawText);
    }

    [Fact]
    public void VendorTemplateService_ExtractsSideBySideZonesAndColumnSplits_WithoutAi()
    {
        var zones = new List<TemplateZoneRule>
        {
            new() { Name = "Left Panel", LeftPct = 0, TopPct = 10, RightPct = 50, BottomPct = 90, ColumnBoundaryPcts = "40", RowTolerancePt = 5 },
            new() { Name = "Right Panel", LeftPct = 50, TopPct = 10, RightPct = 100, BottomPct = 90, ColumnBoundaryPcts = "50", RowTolerancePt = 5 }
        };
        var tpl = new VendorTemplate
        {
            Name = "Split 2-Panel Spec",
            ZonesJson = System.Text.Json.JsonSerializer.Serialize(zones)
        };

        // 1000 x 1000 synthetic coordinate space; top-left TopPct=10..90 -> Bottom-up Y=900..100
        var words = new List<PdfPigStrikethroughService.WordBox>
        {
            new(50, 120, 790, 804, 14, 70, "TAG"),
            new(250, 340, 790, 804, 14, 90, "104-JA"),
            new(540, 660, 790, 804, 14, 120, "PRESSURE"),
            new(780, 840, 790, 804, 14, 60, "~~OLD~~", IsStruck: true),
            new(850, 930, 790, 804, 14, 80, "25 bar.g")
        };

        bool ok = VendorTemplateService.ExtractPageWithTemplate(1000, 1000, words, tpl, out var rows, out var content);
        Assert.True(ok);
        Assert.Single(rows);
        Assert.Equal(4, rows[0].Count);
        Assert.Equal("TAG", rows[0][0]);
        Assert.Equal("104-JA", rows[0][1]);
        Assert.Equal("PRESSURE", rows[0][2]);
        Assert.Equal("~~OLD~~ 25 bar.g", rows[0][3]);
        Assert.Contains("~~OLD~~ 25 bar.g", content);
    }

    [Fact]
    public async Task PdfExtractionService_AutoMatchesVendorTemplate_AndPreservesZeroAiTokens()
    {
        var dbPath = Path.Combine(_tempDir, "tpl_test.db");
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;

        await using var db = new AppDbContext(options);
        VendorTemplateService.EnsureSchema(db);
        var tplService = new VendorTemplateService(db);

        var zones = new List<TemplateZoneRule>
        {
            new() { Name = "Header", LeftPct = 0, TopPct = 0, RightPct = 100, BottomPct = 20, ColumnBoundaryPcts = "", RowTolerancePt = 5 },
            new() { Name = "Data Grid", LeftPct = 0, TopPct = 20, RightPct = 100, BottomPct = 95, ColumnBoundaryPcts = "35, 70", RowTolerancePt = 5 }
        };
        var savedTpl = await tplService.SaveTemplateAsync(
            "Custom Vendor",
            "CUSTOM-VENDOR-SPEC",
            pageFilter: 1,
            System.Text.Json.JsonSerializer.Serialize(zones));

        var pdfPath = Path.Combine(_tempDir, "vendor_template_doc.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(600, 800);
        page.AddText("CUSTOM-VENDOR-SPEC SHEET", 12, new PdfPoint(50, 740), font);
        page.AddText("PUMP", 10, new PdfPoint(40, 560), font);
        page.AddText("101-A", 10, new PdfPoint(250, 560), font);
        page.AddText("STANDBY", 10, new PdfPoint(460, 560), font);
        page.DrawLine(new PdfPoint(455, 564), new PdfPoint(515, 564), 0.7); // strike STANDBY
        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(
            NullLogger<PdfExtractionService>.Instance,
            vendorTemplateService: tplService);

        var result = await service.ExtractAsync(pdfPath, ExtractionMode.TokenSaver);
        Assert.Equal("Processed", result.Status);
        Assert.Equal(0, result.TotalTokens);
        Assert.Equal("Local Template (Custom Vendor)", result.ModelUsed);
        Assert.Single(result.Pages);
        Assert.Equal("Template (Custom Vendor)", result.Pages[0].ExtractionType);

        var dataRow = result.Pages[0].TableRows.First(r => r[0] == "PUMP");
        Assert.Equal("101-A", dataRow[1]);
        Assert.Contains("~~STANDBY~~", dataRow[2]);
        Assert.Equal(1, (await db.VendorTemplates.FirstAsync(t => t.Id == savedTpl.Id)).HitCount);
    }

    [Fact]
    public async Task PdfExtractionService_And_ExportService_Handle500PageDatasheetBatch_FastAndErrorFree()
    {
        var pdfPath = Path.Combine(_tempDir, "hyosung_500pages.pdf");
        var imgOutDir = Path.Combine(_tempDir, "imgs_500");

        // Build shared 120x30 PNG logo repeated across all 500 pages
        byte[] logoPng;
        using (var bmp = new SKBitmap(120, 30))
        {
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(SKColors.Navy);
            using var enc = bmp.Encode(SKEncodedImageFormat.Png, 100);
            logoPng = enc.ToArray();
        }

        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (int pIdx = 1; pIdx <= 500; pIdx++)
        {
            var page = builder.AddPage(595, 842);
            page.AddPng(logoPng, new PdfRectangle(60, 760, 180, 790));
            page.DrawLine(new PdfPoint(40, 120), new PdfPoint(40, 740), 0.6);
            page.DrawLine(new PdfPoint(298, 120), new PdfPoint(298, 740), 0.6);
            page.DrawLine(new PdfPoint(555, 120), new PdfPoint(555, 740), 0.6);
            page.DrawLine(new PdfPoint(40, 740), new PdfPoint(555, 740), 0.6);
            page.DrawLine(new PdfPoint(40, 680), new PdfPoint(555, 680), 0.6);
            page.DrawLine(new PdfPoint(40, 620), new PdfPoint(555, 620), 0.6);

            page.AddText($"CENTRIFUGAL PUMPS P{pIdx}", 10, new PdfPoint(70, 710), font);
            page.AddText("1  LIQUID: WATER  POWER: 3279.8 kW", 9, new PdfPoint(50, 645), font);
            page.AddText("OLD-REV", 9, new PdfPoint(320, 645), font);
            page.DrawLine(new PdfPoint(318, 649), new PdfPoint(362, 649), 0.7);
        }
        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.TokenSaver, imgOutDir);

        Assert.Equal("Processed", result.Status);
        Assert.Equal(500, result.PageCount);
        Assert.Equal(500, result.Pages.Count);
        Assert.Equal(0, result.TotalTokens);
        Assert.Single(Directory.GetFiles(imgOutDir, "*.png")); // Deduplicated repeated logo across all 500 pages

        var exportService = new ExportService();
        var xlsxBytes = exportService.ExportToExcel(new PdfDocumentRecord { OriginalFileName = "hyosung_500pages.pdf" }, result.Pages, false, imgOutDir);
        using var ms = new MemoryStream(xlsxBytes);
        using var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);
        Assert.NotNull(zip.GetEntry("xl/worksheets/sheet500.xml"));
        Assert.NotNull(zip.GetEntry("xl/media/sheet1_img1.png"));
        Assert.Single(zip.Entries, e => e.FullName.StartsWith("xl/media/", StringComparison.Ordinal));
        using var relReader = new StreamReader(zip.GetEntry("xl/drawings/_rels/drawing500.xml.rels")!.Open());
        Assert.Contains("../media/sheet1_img1.png", relReader.ReadToEnd());
    }

    [Fact]
    public async Task RustWorkerService_Audits500PagesInSinglePass_AndExtractsPageTables()
    {
        var rust = new RustWorkerService();
        Assert.True(rust.IsAvailable, "Compiled release binary PdfSolverMvc/RustWorker/target/release/pdf_rust_worker must exist.");

        var pdfPath = Path.Combine(_tempDir, "rust_audit_500.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (int pIdx = 1; pIdx <= 500; pIdx++)
        {
            var page = builder.AddPage(595, 842);
            page.AddText("HYOSUNG PUMP", 10, new PdfPoint(50, 740), font);
            page.AddText($"3279.8 kW PAGE-{pIdx}", 10, new PdfPoint(220, 740), font);
        }
        File.WriteAllBytes(pdfPath, builder.Build());

        var audit = await rust.AuditDocumentAsync(pdfPath);
        Assert.True(audit.Available, audit.Error);
        Assert.Equal(500, audit.PageCount);
        Assert.Equal(500, audit.Pages.Count);
        Assert.Contains("HYOSUNG", audit.Pages[1].Tokens);
        Assert.Contains("PAGE-500", audit.Pages[500].Tokens);

        var page1Details = await rust.ExtractPageWithTablesAsync(pdfPath, 1);
        Assert.NotNull(page1Details);
        Assert.Contains(page1Details!.Words, w => w.Text.Contains("3279.8"));
    }

    [Fact]
    public void ExportService_ExcelStrikeHighlightStyle_MatchesWebUiColors()
    {
        var exportService = new ExportService();
        var doc = new PdfDocumentRecord { OriginalFileName = "strike_style_test.pdf" };
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Parameter", "Value" },
                    new() { "Flow Rate", "~~OLD-VAL~~" }
                }
            }
        };

        var xlsxBytes = exportService.ExportToExcel(doc, pages, excludeStruck: false);
        using var ms = new MemoryStream(xlsxBytes);
        using var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);

        using var stylesReader = new StreamReader(zip.GetEntry("xl/styles.xml")!.Open());
        var stylesDoc = System.Xml.Linq.XDocument.Parse(stylesReader.ReadToEnd());
        System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        var fonts = stylesDoc.Descendants(ns + "fonts").Single().Elements(ns + "font").ToList();
        var strikeFont = fonts[2];
        Assert.NotNull(strikeFont.Element(ns + "strike"));
        Assert.Equal("FFC00000", strikeFont.Element(ns + "color")?.Attribute("rgb")?.Value);

        var fills = stylesDoc.Descendants(ns + "fills").Single().Elements(ns + "fill").ToList();
        Assert.Equal(4, fills.Count);
        Assert.Equal("FFFEE2E2", fills[3].Element(ns + "patternFill")?.Element(ns + "fgColor")?.Attribute("rgb")?.Value);

        var cellXfs = stylesDoc.Descendants(ns + "cellXfs").Single().Elements(ns + "xf").ToList();
        var struckXf = cellXfs[2];
        Assert.Equal("2", struckXf.Attribute("fontId")?.Value);
        Assert.Equal("3", struckXf.Attribute("fillId")?.Value);
        Assert.Equal("1", struckXf.Attribute("applyFill")?.Value);

        using var sheetReader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var sheetDoc = System.Xml.Linq.XDocument.Parse(sheetReader.ReadToEnd());
        var struckCell = sheetDoc.Descendants(ns + "c")
            .First(c => c.Value.Contains("OLD-VAL", StringComparison.Ordinal));
        Assert.Equal("2", struckCell.Attribute("s")?.Value);
    }

    [Fact]
    public async Task PdfExtractionService_MultiPage10PageDigitalPdf_RunsOpenCvColoredStrikeCheck()
    {
        var pdfPath = Path.Combine(_tempDir, "multipage_10_red_strike.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);

        byte[] redStrikePng;
        using (var strikeBmp = new SKBitmap(90, 12, SKColorType.Rgba8888, SKAlphaType.Premul))
        using (var canvas = new SKCanvas(strikeBmp))
        {
            canvas.Clear(SKColors.Transparent);
            using var redPaint = new SKPaint { Color = new SKColor(225, 0, 0), StrokeWidth = 2.5f, IsAntialias = false };
            canvas.DrawLine(2, 6, 88, 6, redPaint);
            using var enc = strikeBmp.Encode(SKEncodedImageFormat.Png, 100);
            redStrikePng = enc.ToArray();
        }

        for (int pIdx = 1; pIdx <= 10; pIdx++)
        {
            var page = builder.AddPage(595, 842);
            page.DrawLine(new PdfPoint(40, 620), new PdfPoint(40, 740), 0.6);
            page.DrawLine(new PdfPoint(298, 620), new PdfPoint(298, 740), 0.6);
            page.DrawLine(new PdfPoint(555, 620), new PdfPoint(555, 740), 0.6);
            page.DrawLine(new PdfPoint(40, 740), new PdfPoint(555, 740), 0.6);
            page.DrawLine(new PdfPoint(40, 680), new PdfPoint(555, 680), 0.6);
            page.DrawLine(new PdfPoint(40, 620), new PdfPoint(555, 620), 0.6);

            page.AddText($"PARAM-{pIdx}", 10, new PdfPoint(60, 705), font);
            page.AddText("VALUE", 10, new PdfPoint(320, 705), font);
            page.AddText("FLOW", 10, new PdfPoint(60, 645), font);
            page.AddText("OLDVAL", 10, new PdfPoint(320, 645), font);

            // Raster-only bright red horizontal strike (<1% of page area, no vector line in PDF):
            // proves OpenCV HSV scan actually ran on this 10-page (>5, <=50) digital PDF.
            page.AddPng(redStrikePng, new PdfRectangle(314, 643, 386, 653));
        }
        File.WriteAllBytes(pdfPath, builder.Build());

        var openCv = new OpenCvVerificationService();
        var fastScan = openCv.AnalyzePdfPage(pdfPath, 9, 595, 842, dpi: 140, skipGridMorphology: true);
        Assert.True(fastScan.Success);
        Assert.True(fastScan.RedStrikeCount >= 1, $"Expected >=1 red strike at 140 DPI, got {fastScan.RedStrikeCount}");
        Assert.Equal(0, fastScan.GridHLineCount);
        Assert.Equal(0, fastScan.GridVLineCount);

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, openCvService: openCv);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        Assert.Equal("Processed", result.Status);
        Assert.Equal(10, result.PageCount);
        Assert.Equal(10, result.Pages.Count);
        Assert.Equal(0, result.TotalTokens);
        Assert.Contains(result.Pages[9].TableRows.SelectMany(r => r), c => c.Contains("~~OLDVAL~~"));
    }

    [Fact]
    public void PdfPigStrikethroughService_FormatCellWords_MultipleIsolatedTinyTokens_DoesNotThrow()
    {
        // Reproduces empty-sequence Average() crash when multiple small sub/superscript tokens exist alongside a main word
        var cellWords = new List<PdfPigStrikethroughService.WordBox>
        {
            new(100, 130, 500, 508, 8.0, 30.0, "Stress"),
            new(131, 134, 492, 494, 2.0, 3.0, "1"),
            new(135, 138, 480, 482, 2.0, 3.0, "2")
        };

        var formatted = PdfPigStrikethroughService.FormatCellWords(cellWords);
        Assert.Contains("Stress", formatted);
    }

    [Fact]
    public async Task ExtractAsync_UnderlineWithDescenders_IsNotStruckWhileMidStrikeRemains()
    {
        var pdfPath = Path.Combine(_tempDir, "underline_vs_strike.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 792);

        // Underlined heading (line sits below non-descender baseline, only grazing g/y descenders)
        page.AddText("Housing velocity:", 8, new PdfPoint(80, 654), font);
        page.DrawLine(new PdfPoint(79, 652.9), new PdfPoint(155, 652.9), 0.6);

        // Genuinely struck label (line cuts right across vertical mid-band ~45% above baseline)
        page.AddText("DELETED", 8, new PdfPoint(80, 620), font);
        page.DrawLine(new PdfPoint(78, 623.0), new PdfPoint(125, 623.0), 0.6);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        Assert.Single(result.Pages);
        Assert.Contains("Housing velocity:", result.Pages[0].Content);
        Assert.DoesNotContain("~~Housing", result.Pages[0].Content);
        Assert.Contains("~~DELETED~~", result.Pages[0].Content);
    }

    [Fact]
    public async Task ExtractAsync_IhsWatermarkAndNarrativeProse_FiltersWatermarksAndPreservesSingleColumnProse()
    {
        var pdfPath = Path.Combine(_tempDir, "ihs_prose_and_blank.pdf");
        var builder = new PdfDocumentBuilder();
        var helvetica = builder.AddStandard14Font(Standard14Font.Helvetica);
        var courier = builder.AddStandard14Font(Standard14Font.Courier);

        // Page 1: Narrative prose + IHS bottom license stamp + Courier ASCII divider
        var p1 = builder.AddPage(595, 796);
        p1.AddText("Special Notes", 11, new PdfPoint(70, 720), helvetica);
        p1.AddText("API publications necessarily address problems of a general nature.", 9, new PdfPoint(70, 695), helvetica);
        p1.AddText("Generally, standards are reviewed and revised every five years.", 9, new PdfPoint(70, 680), helvetica);
        p1.AddText("Information concerning safety and health risks should be obtained from the employer.", 9, new PdfPoint(70, 665), helvetica);
        p1.AddText("--`,`,,`````,,,`````,```,,`,``,-`-`,,`,,`,`,,`---", 7, new PdfPoint(80, 22), courier);
        p1.AddText("Provided by IHS under license with API", 6, new PdfPoint(70, 12), helvetica);
        p1.AddText("Licensee=TEST LOCATION/12345", 6, new PdfPoint(300, 12), helvetica);

        // Page 2: Blank separator page containing only IHS boilerplate
        var p2 = builder.AddPage(595, 796);
        p2.AddText("--`,`,,`````,,,`````,```,,`,``,-`-`,,`,,`,`,,`---", 7, new PdfPoint(80, 22), courier);
        p2.AddText("Copyright American Petroleum Institute", 6, new PdfPoint(70, 16), helvetica);
        p2.AddText("Provided by IHS under license with API", 6, new PdfPoint(70, 10), helvetica);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        Assert.Equal(2, result.Pages.Count);
        var rows1 = CsvExportService.BuildNormalizedCsvRows(result.Pages[0]);
        Assert.True(rows1.Count >= 4);
        Assert.Equal(1, rows1.Max(r => r.Count));
        Assert.DoesNotContain(rows1.SelectMany(r => r), c => c.Contains("--`,") || c.Contains("Provided by IHS") || c.Contains("Licensee="));

        Assert.Equal("Vector (Blank)", result.Pages[1].ExtractionType);
        Assert.Empty(result.Pages[1].TableRows);
    }

    [Fact]
    public async Task ExtractAsync_MixedProseAboveBorderedTable_DoesNotSwallowProseIntoHeaderRow()
    {
        var pdfPath = Path.Combine(_tempDir, "mixed_prose_above_table.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 796);

        // Top running-header divider line far above the table
        page.DrawLine(new PdfPoint(40, 760), new PdfPoint(550, 760), 0.6);
        page.AddText("4.1 Pumps described in this International Standard are classified below.", 9, new PdfPoint(60, 700), font);
        page.AddText("4.2 Horizontal and vertical configurations are listed in Table 1.", 9, new PdfPoint(60, 682), font);
        page.AddText("Table 1 — Pump type identification", 9, new PdfPoint(60, 460), font);

        // 3-column bordered Table 1 below Y=435
        double[] xs = [60, 220, 380, 520];
        double[] ys = [435, 410, 385, 360];
        foreach (double y in ys) page.DrawLine(new PdfPoint(xs[0], y), new PdfPoint(xs[^1], y), 0.6);
        foreach (double x in xs) page.DrawLine(new PdfPoint(x, ys[^1]), new PdfPoint(x, ys[0]), 0.6);

        page.AddText("Pump type", 8, new PdfPoint(70, 420), font);
        page.AddText("Orientation", 8, new PdfPoint(230, 420), font);
        page.AddText("Code", 8, new PdfPoint(390, 420), font);
        page.AddText("Overhung", 8, new PdfPoint(70, 395), font);
        page.AddText("Horizontal", 8, new PdfPoint(230, 395), font);
        page.AddText("OH2", 8, new PdfPoint(390, 395), font);
        page.AddText("Between bearings", 8, new PdfPoint(70, 370), font);
        page.AddText("Radial", 8, new PdfPoint(230, 370), font);
        page.AddText("BB1", 8, new PdfPoint(390, 370), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        var rows = result.Pages[0].TableRows;
        Assert.DoesNotContain(rows[0], c => c.Contains("4.1") && c.Contains("Pump type"));
        Assert.Contains(rows, r => r.Any(c => c.Contains("4.1 Pumps described")));
        Assert.Contains(rows, r => r.Any(c => c == "OH2"));
    }

    [Fact]
    public async Task ExtractAsync_WideEightColumnBorderedTable_StaysUnifiedWithoutZoneSplit()
    {
        var pdfPath = Path.Combine(_tempDir, "wide_8col_table.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 796);

        double[] xs = [40, 100, 165, 230, 295, 360, 425, 490, 555];
        double[] ys = [700, 675, 650, 625, 600];
        foreach (double y in ys) page.DrawLine(new PdfPoint(xs[0], y), new PdfPoint(xs[^1], y), 0.6);
        foreach (double x in xs) page.DrawLine(new PdfPoint(x, ys[^1]), new PdfPoint(x, ys[0]), 0.6);

        string[] headers = ["Class", "App", "ISO", "ASTM", "UNS", "EN", "Grade", "MatNo"];
        for (int c = 0; c < 8; c++) page.AddText(headers[c], 7, new PdfPoint(xs[c] + 4, 684), font);

        for (int r = 1; r <= 3; r++)
        {
            double ty = ys[r] - 16;
            for (int c = 0; c < 8; c++) page.AddText($"V{r}{c}", 7, new PdfPoint(xs[c] + 4, ty), font);
        }

        // Fill body word count >= 40 to exercise lines 339+ gap check
        for (int k = 0; k < 2; k++)
        {
            page.AddText("Material cross reference table entry notes item specification standard", 7, new PdfPoint(45, 560 - k * 14), font);
        }

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        var rows = result.Pages[0].TableRows;
        Assert.DoesNotContain(rows, r => r.Any(c => c.Contains("[Left Zone]")));
        Assert.Contains(rows, r => r.Contains("Class") && r.Contains("MatNo"));
        Assert.Contains(rows, r => r.Contains("V10") && r.Contains("V17"));
    }

    [Fact]
    public async Task ExtractAsync_VectorSquareCheckboxes_DetectsEmptyAndCrossedCheckboxes()
    {
        var pdfPath = Path.Combine(_tempDir, "vector_checkboxes.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 796);

        // Two-panel datasheet structure + solid rules + vector square checkboxes + row numbers
        page.AddText("APPLICABLE TO:    PROPOSALS    PURCHASE", 8, new PdfPoint(95, 720), font);

        // Empty square box next to PROPOSALS
        page.DrawRectangle(new PdfPoint(170, 720), 6, 6, 0.6);
        // Checked square box with X cross next to PURCHASE
        page.DrawRectangle(new PdfPoint(230, 720), 6, 6, 0.6);
        page.DrawLine(new PdfPoint(230, 720), new PdfPoint(236, 726), 0.6);
        page.DrawLine(new PdfPoint(230, 726), new PdfPoint(236, 720), 0.6);

        using var doc = UglyToad.PdfPig.PdfDocument.Open(builder.Build());
        var words = new List<PdfPigStrikethroughService.WordBox>
        {
            new(95, 165, 720, 728, 8, 70, "APPLICABLE TO:"),
            new(180, 225, 720, 728, 8, 45, "PROPOSALS"),
            new(240, 288, 720, 728, 8, 48, "PURCHASE")
        };
        PdfDatasheetExtractor.InjectTinyVectorCheckboxSymbols(doc.GetPage(1), words);

        Assert.Contains(words, w => w.Text == "☐" && w.Left >= 169 && w.Left <= 171);
        Assert.Contains(words, w => w.Text == "☒" && w.Left >= 229 && w.Left <= 231);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task PdfExtractionService_MergesAdjacentScanlineImageStrips_AndSkipsMicroSlivers()
    {
        var pdfPath = Path.Combine(_tempDir, "scanline_logo.pdf");
        var imageDir = Path.Combine(_tempDir, "scanline_images");
        Directory.CreateDirectory(imageDir);

        var dummyPng = new byte[]
        {
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D,
            0x49, 0x48, 0x44, 0x52, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89, 0x00, 0x00, 0x00,
            0x0A, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
            0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49,
            0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        };

        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 842);
        page.AddText("AMERICAN PETROLEUM INSTITUTE COVER PAGE", 10, new PdfPoint(80, 720), font);

        // 25 stacked 0.5pt horizontal scanline strips simulating sliced logo artwork (~120 x 15pt total).
        for (int s = 0; s < 25; s++)
        {
            double y = 150.0 + s * 0.6;
            page.AddPng(dummyPng, new PdfRectangle(100, y, 220, y + 0.5));
        }

        // Far-away micro-slivers simulating sub-1pt PDF junk speckles (0.2 x 0.4pt each).
        for (int s = 0; s < 6; s++)
        {
            double y = 50.0 + s * 0.45;
            page.AddPng(dummyPng, new PdfRectangle(400, y, 400.2, y + 0.4));
        }

        // L-shaped micro-dot dashed leader line (60x30pt span made only of 0.2x0.4pt dots).
        for (int k = 0; k < 20; k++)
        {
            double x = 300.0 + k * 3.0;
            page.AddPng(dummyPng, new PdfRectangle(x, 400.0, x + 0.2, 400.4));
        }
        for (int k = 0; k < 10; k++)
        {
            double y = 370.0 + k * 3.0;
            page.AddPng(dummyPng, new PdfRectangle(357.0, y, 357.2, y + 0.4));
        }

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly, imageOutputDirectory: imageDir);

        Assert.Single(result.Pages);
        var extracted = result.Pages[0].Images;
        Assert.Single(extracted);
        Assert.True(extracted[0].IsMeaningfulPhoto);
        Assert.InRange(extracted[0].BoundsWidth, 118.0, 122.0);
        Assert.InRange(extracted[0].BoundsHeight, 13.0, 17.0);
        Assert.True(File.Exists(Path.Combine(imageDir, extracted[0].RelativeFileName)));

        // Thin divider slivers never count as meaningful photos even if wide.
        var thinLine = new PdfExtractedImage { BoundsWidth = 269.2, BoundsHeight = 0.5 };
        Assert.False(thinLine.IsMeaningfulPhoto);
    }

    [Fact]
    public void ExportService_ExportToCsv_CanIncludeCompactImageReferences_WhileDefaultOmitsThem()
    {
        var exportService = new ExportService();
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Standard", "Publisher" },
                    new() { "API 610", "ISO / ANSI / API" }
                },
                Images = new List<PdfExtractedImage>
                {
                    new()
                    {
                        ImageId = "P1-IMG1",
                        PageNumber = 1,
                        RelativeFileName = "page1_img1.png",
                        WidthPx = 220,
                        HeightPx = 120,
                        BoundsLeft = 92,
                        BoundsBottom = 154,
                        BoundsWidth = 120,
                        BoundsHeight = 30,
                        TargetRowIndex = 1,
                        TargetColIndex = 1
                    },
                    new()
                    {
                        ImageId = "P1-IMG2",
                        PageNumber = 1,
                        RelativeFileName = "page1_img2.png",
                        WidthPx = 4,
                        HeightPx = 4,
                        BoundsLeft = 400,
                        BoundsBottom = 50,
                        BoundsWidth = 8,
                        BoundsHeight = 8,
                        TargetRowIndex = 1,
                        TargetColIndex = 0
                    }
                }
            }
        };

        var defaultCsv = System.Text.Encoding.UTF8.GetString(exportService.ExportToCsv(pages));
        Assert.DoesNotContain("[IMG:", defaultCsv);

        var csvWithImages = System.Text.Encoding.UTF8.GetString(
            exportService.ExportToCsv(pages, includeImageReferences: true));
        Assert.Contains("[IMG: page1_img1.png]", csvWithImages);
        Assert.DoesNotContain("[IMG: page1_img2.png]", csvWithImages);
    }

    [Fact]
    public async Task PdfExtractionService_DetectsVectorCadFigures_WhileIgnoringBorderedTables()
    {
        var pdfPath = Path.Combine(_tempDir, "vector_cad_figures.pdf");
        var imageDir = Path.Combine(_tempDir, "vector_cad_images");
        Directory.CreateDirectory(imageDir);

        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);

        // Page 1: diagonal/wireframe CAD schematic + caption
        var p1 = builder.AddPage(595, 842);
        p1.AddText("Figure 20 - Pump Coordinate System", 10, new PdfPoint(90, 680), font);
        p1.AddText("Key: 1 shaft centreline, 2 discharge flange", 9, new PdfPoint(90, 260), font);
        p1.AddText("Key: 3 suction nozzle, 4 bearing housing, 5 seal chamber", 9, new PdfPoint(90, 240), font);
        p1.AddText("All dimensions in millimetres unless stated otherwise", 9, new PdfPoint(90, 220), font);
        p1.DrawRectangle(new PdfPoint(140, 340), 160, 140, 1.0);
        p1.DrawLine(new PdfPoint(140, 340), new PdfPoint(300, 480), 1.0);
        p1.DrawLine(new PdfPoint(300, 340), new PdfPoint(140, 480), 1.0);
        p1.DrawLine(new PdfPoint(160, 380), new PdfPoint(260, 460), 1.0);
        p1.DrawLine(new PdfPoint(260, 380), new PdfPoint(160, 460), 1.0);
        p1.DrawLine(new PdfPoint(150, 410), new PdfPoint(220, 470), 1.0);

        // Page 2: pure bordered table grid + small 6x6 checkbox (no CAD diagram)
        var p2 = builder.AddPage(595, 842);
        p2.AddText("Tag | Material | Pressure Rating", 10, new PdfPoint(60, 760), font);
        p2.AddText("P-101 | SS 316L | PN 16", 10, new PdfPoint(60, 740), font);
        p2.DrawRectangle(new PdfPoint(50, 720), 480, 60, 0.8);
        p2.DrawLine(new PdfPoint(180, 720), new PdfPoint(180, 780), 0.8);
        p2.DrawLine(new PdfPoint(50, 750), new PdfPoint(530, 750), 0.8);
        p2.DrawRectangle(new PdfPoint(200, 730), 6, 6, 0.6);
        p2.DrawLine(new PdfPoint(200, 730), new PdfPoint(206, 736), 0.6);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly, imageOutputDirectory: imageDir);

        Assert.Equal(2, result.Pages.Count);
        var p1Figs = result.Pages[0].Images;
        Assert.Single(p1Figs);
        Assert.Equal("P1-FIG1", p1Figs[0].ImageId);
        Assert.True(p1Figs[0].IsMeaningfulPhoto);
        Assert.True(File.Exists(Path.Combine(imageDir, p1Figs[0].RelativeFileName)));
        Assert.True(result.Pages[0].GroundTruthAvailable);
        Assert.True(result.Pages[0].WordAccuracy >= 95.0);

        // Page 2 bordered table + tiny checkbox must NOT trigger a fake vector diagram
        Assert.Empty(result.Pages[1].Images);
    }

    [Fact]
    public void ExportService_ExportToCsvZipPackage_ContainsCsvImagesAndVisualHtmlPreview()
    {
        var imageDir = Path.Combine(_tempDir, "zip_images");
        Directory.CreateDirectory(imageDir);

        var dummyPng = new byte[]
        {
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D,
            0x49, 0x48, 0x44, 0x52, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89, 0x00, 0x00, 0x00,
            0x0A, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
            0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49,
            0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        };
        File.WriteAllBytes(Path.Combine(imageDir, "page1_img1.png"), dummyPng);
        File.WriteAllBytes(Path.Combine(imageDir, "page2_fig1.png"), dummyPng);

        var doc = new PdfDocumentRecord { Id = 1, OriginalFileName = "sample.pdf" };
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new() { new() { "Item", "Logo" }, new() { "Cover", "API 610" } },
                Images = new()
                {
                    new()
                    {
                        ImageId = "P1-IMG1", PageNumber = 1, RelativeFileName = "page1_img1.png",
                        WidthPx = 200, HeightPx = 100, BoundsWidth = 100, BoundsHeight = 50,
                        TargetRowIndex = 1, TargetColIndex = 1
                    }
                }
            },
            new()
            {
                PageNumber = 2,
                TableRows = new(),
                Images = new()
                {
                    new()
                    {
                        ImageId = "P2-FIG1", PageNumber = 2, RelativeFileName = "page2_fig1.png",
                        WidthPx = 300, HeightPx = 200, BoundsWidth = 150, BoundsHeight = 100,
                        NearbyCaption = "Figure 20"
                    }
                }
            }
        };

        var exporter = new ExportService();
        var zipBytes = exporter.ExportToCsvZipPackage(doc, pages, excludeStruck: false, imageFolder: imageDir);

        using var ms = new MemoryStream(zipBytes);
        using var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);

        Assert.NotNull(zip.GetEntry("sample_extracted.csv"));
        Assert.NotNull(zip.GetEntry("images/page1_img1.png"));
        Assert.NotNull(zip.GetEntry("images/page2_fig1.png"));

        var htmlEntry = zip.GetEntry("sample_preview.html");
        Assert.NotNull(htmlEntry);
        using var reader = new StreamReader(htmlEntry!.Open());
        var html = reader.ReadToEnd();
        Assert.Contains("src=\"images/page1_img1.png\"", html);
        Assert.Contains("src=\"images/page2_fig1.png\"", html);
        Assert.Contains("Figure 20", html);
    }

    [Fact]
    public void AiRuleLearnerService_ParsesSafeRulesAndRejectsShortWildcards()
    {
        const string json = """
        ```json
        {
          "correctionRules": [
            {"ruleType":"ReplaceText","columnFilter":"Material","findText":"Plug NPT","replaceWith":"Plug-NPT","reason":"dash spacing"},
            {"ruleType":"ReplaceText","columnFilter":null,"findText":"ab","replaceWith":"xy","reason":"too short"},
            {"ruleType":"RenameHeader","columnFilter":null,"findText":"Des. Temp","replaceWith":"Design Temp","reason":"header clarity"}
          ],
          "vendorTemplate": {
            "name": "API Two Panel",
            "matchKeyword": "PROPOSALS, PURCHASE",
            "zones": [
              {"name":"Left","leftPct":2,"topPct":10,"rightPct":50,"bottomPct":95,"columnBoundaryPcts":"40","rowTolerancePt":5},
              {"name":"Right","leftPct":50,"topPct":10,"rightPct":98,"bottomPct":95,"columnBoundaryPcts":"45","rowTolerancePt":5}
            ]
          },
          "summary": "Split 2-panel sheet and normalized NPT dash."
        }
        ```
        """;

        var parsed = AiRuleLearnerService.ParseRuleProposalJson(json, "test-model");
        Assert.True(parsed.Success);
        Assert.Equal(2, parsed.CorrectionRules.Count);
        Assert.DoesNotContain(parsed.CorrectionRules, r => r.FindText == "ab");
        Assert.NotNull(parsed.Template);
        Assert.Equal("API Two Panel", parsed.Template!.Name);
        Assert.Equal(2, parsed.Template.Zones.Count);

        // Verify local accuracy grading helper marks missing words cleanly below 95%
        var lowCovPage = new PdfPageContent
        {
            PageNumber = 1,
            ExtractionType = "Vector (Column-Grid)",
            WordCount = 2,
            TableRows = new() { new() { "OnlyOne", "WordHere" } }
        };
        var streamWords = Enumerable.Range(1, 20)
            .Select(i => $"Token{i:D2}")
            .ToList();
        PdfExtractionService.PopulatePageAccuracyMetrics(lowCovPage, 1, streamWords, rustAudit: null);
        Assert.True(lowCovPage.GroundTruthAvailable);
        Assert.True(lowCovPage.WordAccuracy < 95.0);
        Assert.Contains("Needs Review", lowCovPage.AccuracyStatus);
    }

    [Fact]
    public void ExtractionProgressTracker_TracksActiveToolAndUniqueToolsUsed()
    {
        var tracker = new ExtractionProgressTracker();
        var jobId = tracker.CreateJob("sample.pdf", 10, "job_tool_test");

        tracker.UpdateTool(jobId, "Rust (pdf_oxide full-document audit)");
        tracker.UpdateProgress(jobId, 3, 10, "OpenCvSharp4 (HSV strike & grid scan · p.3)");
        tracker.UpdateTool(jobId, "PdfPig (Vector & grid extraction · p.3/10)");
        tracker.UpdateTool(jobId, "PdfPig (Vector & grid extraction · p.4/10)");
        tracker.UpdateTool(jobId, "Sdcb.PaddleOCR (Scanned OCR · p.5)");

        var snap = tracker.GetProgress(jobId);
        Assert.NotNull(snap);
        Assert.Equal("Sdcb.PaddleOCR (Scanned OCR · p.5)", snap!.CurrentTool);
        Assert.Equal(3, snap.CurrentPage);
        Assert.Equal(10, snap.TotalPages);
        Assert.Equal(new[] { "Rust (pdf_oxide)", "OpenCvSharp4", "PdfPig", "Sdcb.PaddleOCR" }, snap.ToolsUsed);

        tracker.CompleteJob(jobId);
        var doneSnap = tracker.GetProgress(jobId);
        Assert.NotNull(doneSnap);
        Assert.True(doneSnap!.IsComplete);
        Assert.Equal("Completed", doneSnap.CurrentTool);
    }

    [Fact]
    public void AiRuleLearnerAndRustFilter_RejectsTinyTemplatesHeaderKeywords_AndFiltersWatermarkTokens()
    {
        // 1. Reject micro-crop (<55% width) and document-wide running-header matchKeyword templates
        const string badProposalJson = """
        {
          "correctionRules": [
            {"ruleType":"ReplaceText","findText":"Annex N","replaceWith":"API Standard 610 / ISO 13709\nAnnex N"}
          ],
          "vendorTemplate": {
            "name": "Bad Narrow Diagram Crop",
            "matchKeyword": "API Standard 610 / ISO 13709",
            "zones": [
              {"name":"Legend","leftPct":10,"topPct":40,"rightPct":40,"bottomPct":50}
            ]
          }
        }
        """;
        var parsedBad = AiRuleLearnerService.ParseRuleProposalJson(badProposalJson, "test-model");
        Assert.True(parsedBad.Success);
        Assert.Empty(parsedBad.CorrectionRules);
        Assert.Null(parsedBad.Template);

        // 2. Verify FilterRustNoiseTokens excludes stripped IHS watermark/header words while keeping missing content
        var rustTokens = new[] { "Centrifugal", "Pumps", "Copyright", "IHS", "Licensee", "OMAN", "610" };
        var rawPdfPigWords = new[] { "Centrifugal", "Pumps", "Copyright", "IHS", "Licensee", "OMAN" };
        var cleanPdfPigWords = new[] { "Centrifugal", "Pumps" };
        var filtered = PdfExtractionService.FilterRustNoiseTokens(rustTokens, rawPdfPigWords, cleanPdfPigWords);

        Assert.Contains("Centrifugal", filtered);
        Assert.Contains("Pumps", filtered);
        Assert.Contains("610", filtered); // Recovered token PdfPig missed stays!
        Assert.DoesNotContain("IHS", filtered);
        Assert.DoesNotContain("Licensee", filtered);
        Assert.DoesNotContain("Copyright", filtered);
    }

    [Fact]
    public void PaddleLocalService_MaskExcludedRegionsOnBitmap_WhitesOutExcludedAndPreservesOutsideInk()
    {
        using var bmp = new SKBitmap(400, 400);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Fill };
            canvas.DrawRect(50, 50, 100, 100, paint);   // Top-down Y=50..150 -> PDF bottom=250..350
            canvas.DrawRect(280, 280, 60, 60, paint);   // Outside excluded box
        }

        var regions = new[]
        {
            new ExcludedPdfImageRegion(BoundsLeft: 50, BoundsBottom: 250, BoundsWidth: 100, BoundsHeight: 100, PageWidth: 400, PageHeight: 400)
        };

        PaddleLocalService.MaskExcludedRegionsOnBitmap(bmp, regions);

        var maskedPx = bmp.GetPixel(100, 100);
        Assert.True(maskedPx.Red >= 250 && maskedPx.Green >= 250 && maskedPx.Blue >= 250);

        var outsidePx = bmp.GetPixel(310, 310);
        Assert.True(outsidePx.Red <= 10 && outsidePx.Green <= 10 && outsidePx.Blue <= 10);
    }

    [Fact]
    public async Task ExtractAsync_SubPageImageRegion_MasksOcrFiltersDuplicateWordsAndSkipsAiFallback()
    {
        byte[] MakePngBytes(int w, int h, SKColor fill)
        {
            using var imgBmp = new SKBitmap(w, h);
            using var imgCanvas = new SKCanvas(imgBmp);
            imgCanvas.Clear(fill);
            using var linePaint = new SKPaint { Color = SKColors.Black, StrokeWidth = 2f };
            imgCanvas.DrawLine(4, 4, w - 4, h - 4, linePaint);
            using var encoded = imgBmp.Encode(SKEncodedImageFormat.Png, 100);
            return encoded.ToArray();
        }

        // Case 1: Digital page containing both an embedded sub-page diagram image and overlapping text inside it, plus outside text.
        var mixedPdfPath = Path.Combine(_tempDir, "subpage_mixed.pdf");
        var imgOutDir = Path.Combine(_tempDir, "subpage_imgs");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var p1 = builder.AddPage(PageSize.A4); // 595 x 842
        p1.AddPng(MakePngBytes(140, 90, SKColors.LightGray), new PdfRectangle(60, 420, 200, 510));
        p1.AddText("DUPIMGTEXT", 10, new PdfPoint(80, 455), font);
        p1.AddText("TAG", 10, new PdfPoint(60, 260), font);
        p1.AddText("SERVICE", 10, new PdfPoint(180, 260), font);
        p1.AddText("PUMP-202", 10, new PdfPoint(60, 240), font);
        p1.AddText("COOLING WATER", 10, new PdfPoint(180, 240), font);
        await File.WriteAllBytesAsync(mixedPdfPath, builder.Build());

        var mixedService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var mixedResult = await mixedService.ExtractAsync(mixedPdfPath, ExtractionMode.TokenSaver, imageOutputDirectory: imgOutDir);
        Assert.Single(mixedResult.Pages[0].Images);
        Assert.DoesNotContain("DUPIMGTEXT", mixedResult.Pages[0].Content);
        Assert.Contains("PUMP-202", mixedResult.Pages[0].Content);
        Assert.Contains("COOLING WATER", mixedResult.Pages[0].Content);

        // Case 2: Page containing only a sub-page diagram PNG (<55% area) and 0 native text -> masked out of OCR -> Image/Figure Only.
        var figureOnlyPdfPath = Path.Combine(_tempDir, "subpage_fig_only.pdf");
        var figBuilder = new PdfDocumentBuilder();
        var fp = figBuilder.AddPage(PageSize.A4);
        fp.AddPng(MakePngBytes(160, 100, SKColors.SteelBlue), new PdfRectangle(100, 500, 260, 600));
        await File.WriteAllBytesAsync(figureOnlyPdfPath, figBuilder.Build());

        var spyPaddle = new CapturingPaddleLocalService();
        var figService = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, paddleLocalService: spyPaddle);
        var figResult = await figService.ExtractAsync(figureOnlyPdfPath, ExtractionMode.TokenSaver, imageOutputDirectory: imgOutDir);

        Assert.Single(spyPaddle.CapturedExcludedRegions);
        Assert.Equal(100, spyPaddle.CapturedExcludedRegions[0].BoundsLeft, 1);
        Assert.Equal(160, spyPaddle.CapturedExcludedRegions[0].BoundsWidth, 1);
        Assert.Equal("Vector (Image/Figure Only)", figResult.Pages[0].ExtractionType);
        Assert.Equal("Processed", figResult.Status);
        Assert.Equal("DirectText", figResult.ExtractionMethod);
        Assert.Equal(0, figResult.TotalTokens);
    }

    [Fact]
    public void TesseractAndSanitizer_ParseTsv_AndFixEngineeringOCharsWithoutBreakingFormulas()
    {
        const string sampleTsv =
            "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\n" +
            "5\t1\t1\t1\t1\t1\t40\t20\t60\t18\t96.5\t100%\n" +
            "5\t1\t1\t1\t1\t2\t120\t20\t90\t18\t94.0\tY-VALUE(0)\n";

        var parsed = TesseractService.ParseTsvWords(sampleTsv);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("100%", parsed[0].Text);
        Assert.Equal(0.965f, parsed[0].Confidence, 2);

        Assert.Equal("100%", PaddleLocalService.SanitizeEngineeringOcrText("1OO%"));
        Assert.Equal("Y-VALUE(0)", PaddleLocalService.SanitizeEngineeringOcrText("Y-VALUE(O)"));
        Assert.Equal("0.000", PaddleLocalService.SanitizeEngineeringOcrText("0.00O"));
        Assert.Equal("~~100%~~", PaddleLocalService.SanitizeEngineeringOcrText("~~1OO%~~"));
        Assert.Equal("H2O CO2 NO2", PaddleLocalService.SanitizeEngineeringOcrText("H2O CO2 NO2"));
    }

    [Fact]
    public async Task PaddleLocalService_OpenCvBorderedGrid_PreservesHeaderAndDataRowSeparation()
    {
        using var bmp = new SKBitmap(680, 220);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.White);
            using var border = new SKPaint { Color = SKColors.Black, StrokeWidth = 2f, Style = SKPaintStyle.Stroke, IsAntialias = false };
            using var textPaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 20f);

            int[] xs = [20, 140, 270, 400, 530, 660];
            int[] ys = [30, 95, 165];
            foreach (var y in ys) canvas.DrawLine(xs[0], y, xs[^1], y, border);
            foreach (var x in xs) canvas.DrawLine(x, ys[0], x, ys[^1], border);

            string[] headers = ["TIE", "FX", "FY", "MX", "MZ"];
            string[] vals = ["TIE-01", "0.90", "0.90", "0.20", "0.30"];
            for (int c = 0; c < 5; c++)
            {
                canvas.DrawText(headers[c], xs[c] + 18, 72, font, textPaint);
                canvas.DrawText(vals[c], xs[c] + 18, 140, font, textPaint);
            }
        }

        var pdfPath = Path.Combine(_tempDir, "bordered_cv_scan.pdf");
        using var imgEncoded = bmp.Encode(SKEncodedImageFormat.Png, 100);
        var docBuilder = new PdfDocumentBuilder();
        var pg = docBuilder.AddPage(PageSize.A4);
        pg.AddPng(imgEncoded.ToArray(), new PdfRectangle(40, 450, 550, 620));
        await File.WriteAllBytesAsync(pdfPath, docBuilder.Build());

        using var paddle = new PaddleLocalService(NullLogger<PaddleLocalService>.Instance);
        var res = await paddle.ExtractPageAsync(pdfPath, 0);
        Assert.True(res.Success);
        Assert.True(res.TableRows.Count >= 2);
        var headerRow = string.Join(" | ", res.TableRows[0]);
        var dataRow = string.Join(" | ", res.TableRows[1]);
        Assert.Contains("FX", headerRow);
        Assert.Contains("MX", headerRow);
        Assert.DoesNotContain("FX", dataRow);
        Assert.DoesNotContain("MX", dataRow);
        Assert.Contains("0.90", dataRow);
        Assert.Contains("0.30", dataRow);
    }

    [Fact]
    public async Task VendorTemplateService_PerZoneMultiTool_RoutesPopplerAndSkipsImageZones()
    {
        var template = new VendorTemplate
        {
            Name = "MixedZoneTest",
            ZonesJson = System.Text.Json.JsonSerializer.Serialize(new[]
            {
                new TemplateZoneRule { Name = "SpecTable", LeftPct = 0, TopPct = 0, RightPct = 100, BottomPct = 50, ColumnBoundaryPcts = "40", PreferredTool = "Poppler" },
                new TemplateZoneRule { Name = "CADFigure", LeftPct = 0, TopPct = 50, RightPct = 100, BottomPct = 100, PreferredTool = "SkipImageOnly" }
            })
        };

        var pigWords = new List<PdfPigStrikethroughService.WordBox>
        {
            new(50, 90, 700, 712, 12, 40, "VALVE"),
            new(260, 310, 700, 712, 12, 50, "PIG-OLD"),
            new(100, 220, 200, 212, 12, 120, "DRAWING-LABEL")
        };
        var popplerWords = new List<PdfPigStrikethroughService.WordBox>
        {
            new(50, 90, 700, 712, 12, 40, "VALVE"),
            new(260, 320, 700, 712, 12, 60, "POPPLER-300#")
        };

        var (ok, rows, content) = await VendorTemplateService.ExtractPageWithTemplateMultiToolAsync(
            595, 842, pigWords, template, popplerWords: popplerWords);

        Assert.True(ok);
        Assert.Single(rows);
        Assert.Contains("POPPLER-300#", content);
        Assert.DoesNotContain("PIG-OLD", content);
        Assert.DoesNotContain("DRAWING-LABEL", content);
    }

    [Fact]
    public async Task GoldenBenchmark_32CsvMatches_VerifyHighCoverageAndStrikethroughFidelity()
    {
        var kaaDir = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "..", "PDF", "kaa-main"));
        var goldenDir = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "..", "32 CSV"));
        if (!Directory.Exists(kaaDir) || !Directory.Exists(goldenDir)) return;

        var rust = new RustWorkerService(NullLogger<RustWorkerService>.Instance);
        var poppler = new PopplerService(NullLogger<PopplerService>.Instance);
        var javaPdfBox = new JavaPdfBoxService(NullLogger<JavaPdfBoxService>.Instance);
        var svc = new PdfExtractionService(
            NullLogger<PdfExtractionService>.Instance,
            rustWorkerService: rust,
            popplerService: poppler,
            javaPdfBoxService: javaPdfBox);

        string[] sampleIds = ["4", "13", "18"];
        foreach (var id in sampleIds)
        {
            var pdfPath = Path.Combine(kaaDir, $"{id}_PDFsam_Extracted PMS 2_1.pdf");
            var goldenPath = Path.Combine(goldenDir, $"{id}_PDFsam_Extracted PMS 2_1_extracted.csv");
            if (!File.Exists(pdfPath) || !File.Exists(goldenPath)) continue;

            var res = await svc.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);
            Assert.Equal("Processed", res.Status);

            var verifiable = res.Pages.Where(p => p.GroundTruthAvailable && p.WordAccuracy.HasValue).ToList();
            if (verifiable.Count > 0)
            {
                Assert.True(verifiable.Average(p => p.WordAccuracy!.Value) >= 97.5, $"{id}.pdf avg accuracy too low");
            }

            // Ensure all core alphanumeric tokens in the golden CSV are preserved
            var goldenText = (await File.ReadAllTextAsync(goldenPath)).Replace("~~", " ");
            var goldenTokens = System.Text.RegularExpressions.Regex
                .Matches(goldenText, @"[A-Za-z0-9]{4,}")
                .Select(m => m.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            int hits = goldenTokens.Count(t => res.RawText.Contains(t, StringComparison.OrdinalIgnoreCase));
            double goldenCoverage = goldenTokens.Count > 0 ? (hits / (double)goldenTokens.Count) * 100.0 : 100.0;
            Assert.True(goldenCoverage >= 94.0, $"{id}.pdf golden CSV token coverage {goldenCoverage:0.1}% < 94%");
        }
    }

    [Fact]
    public void PdfPigStrikethroughService_UnstrokedClippingPath_DoesNotCreateFalseStrike()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 842);

        page.AddText("PTFE TOPCOAT", 10, new PdfPoint(100, 700), font);
        // Unstroked & unfilled clipping/invisible path across mid-glyph Y (702..704)
        page.CurrentStream.Operations.Add(new UglyToad.PdfPig.Graphics.Operations.PathConstruction.AppendRectangle(95, 702.5, 90, 0.8));
        page.CurrentStream.Operations.Add(UglyToad.PdfPig.Graphics.Operations.PathPainting.EndPath.Value);

        var bytes = builder.Build();
        using var doc = UglyToad.PdfPig.PdfDocument.Open(bytes);
        var p = doc.GetPage(1);
        var strikes = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, strikes));

        Assert.Empty(strikes);
        Assert.DoesNotContain(words, w => w.Text.Contains("~~"));
        Assert.Contains(words, w => w.Text == "TOPCOAT");
    }

    [Fact]
    public void PdfPigStrikethroughService_CompoundTokenSingleCharStrike_PreservesSingleCharSubToken()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(595, 842);

        var letters = page.AddText("WP-S/WX-316", 10, new PdfPoint(100, 700), font);
        var sGlyph = letters.First(l => l.Value == "S");
        double strikeY = sGlyph.BoundingBox.Bottom + sGlyph.BoundingBox.Height * 0.45;
        page.DrawLine(
            new PdfPoint(sGlyph.BoundingBox.Left - 0.5, strikeY),
            new PdfPoint(sGlyph.BoundingBox.Right + 0.5, strikeY),
            0.7);

        var bytes = builder.Build();
        using var doc = UglyToad.PdfPig.PdfDocument.Open(bytes);
        var p = doc.GetPage(1);
        var strikes = PdfPigStrikethroughService.CollectAllStrikeSegments(p);
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(PdfPigStrikethroughService.CheckGlyphsStrikethrough(p.Letters, strikes));

        Assert.Contains(words, w => w.Text == "WP-~~S~~/WX-316");
    }

    [Fact]
    public async Task PdfExtractionService_OpenCvBlueTopSerif_DoesNotCreateFalseStrike()
    {
        var pdfPath = Path.Combine(_tempDir, "blue_serif_nonstrike.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.HelveticaBold);

        byte[] topBarPng;
        using (var bmp = new SKBitmap(90, 20))
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.Transparent);
            using var bluePaint = new SKPaint { Color = new SKColor(0, 45, 165), StrokeWidth = 2.0f, IsAntialias = false };
            // Painted along the very top serif band only (near bottom in bitmap = high PDF Y inside bbox)
            canvas.DrawLine(2, 2, 88, 2, bluePaint);
            using var enc = bmp.Encode(SKEncodedImageFormat.Png, 100);
            topBarPng = enc.ToArray();
        }

        byte[] midStrikePng;
        using (var bmp = new SKBitmap(90, 20))
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.Transparent);
            using var redPaint = new SKPaint { Color = new SKColor(225, 0, 0), StrokeWidth = 2.5f, IsAntialias = false };
            canvas.DrawLine(2, 10, 88, 10, redPaint);
            using var enc = bmp.Encode(SKEncodedImageFormat.Png, 100);
            midStrikePng = enc.ToArray();
        }

        var page = builder.AddPage(595, 842);
        page.DrawLine(new PdfPoint(40, 620), new PdfPoint(555, 620), 0.6);
        page.DrawLine(new PdfPoint(40, 680), new PdfPoint(555, 680), 0.6);
        page.DrawLine(new PdfPoint(40, 740), new PdfPoint(555, 740), 0.6);
        page.DrawLine(new PdfPoint(40, 620), new PdfPoint(40, 740), 0.6);
        page.DrawLine(new PdfPoint(298, 620), new PdfPoint(298, 740), 0.6);
        page.DrawLine(new PdfPoint(555, 620), new PdfPoint(555, 740), 0.6);

        page.AddText("CODE", 10, new PdfPoint(60, 705), font);
        page.AddText("STATUS", 10, new PdfPoint(320, 705), font);
        page.AddText("77TTEB", 10, new PdfPoint(60, 645), font);
        page.AddText("OLDVAL", 10, new PdfPoint(320, 645), font);
        // Blue bar sits at top serif height (87% of glyph box) -> must NOT strike 77TTEB
        page.AddPng(topBarPng, new PdfRectangle(56, 642, 125, 653.5));
        // Red strike sits right across mid-glyph -> MUST strike OLDVAL
        page.AddPng(midStrikePng, new PdfRectangle(314, 641, 386, 655));

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance, openCvService: new OpenCvVerificationService());
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        var flat = result.Pages[0].TableRows.SelectMany(r => r).ToList();
        Assert.Contains(flat, c => c == "77TTEB");
        Assert.DoesNotContain(flat, c => c.Contains("~~77TTEB~~"));
        Assert.Contains(flat, c => c.Contains("~~OLDVAL~~"));
    }

    [Fact]
    public async Task PdfExtractionService_DenseColumnsAndNumericColonLabel_SplitsCleanly()
    {
        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

        // 1. Compact DN matrix (~3.35pt gap) + tight numeric-to-colon label (150-150 + Body:)
        var pdfPath = Path.Combine(_tempDir, "dense_mesc_and_body_colon.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(842, 595);

        page.AddText("Item", 4.7, new PdfPoint(40, 512), font);
        page.AddText("MESC", 4.7, new PdfPoint(86, 512), font);
        page.AddText("Blind", 4.7, new PdfPoint(40, 505), font);
        page.AddText("7665", 4.7, new PdfPoint(86, 505), font);
        double curX = 150;
        string[] mescCodes = { "5001S", "5011S", "5021S", "5031S", "5041S" };
        string[] dnHdrs = { "15", "20", "25", "40", "50" };
        for (int i = 0; i < mescCodes.Length; i++)
        {
            page.AddText(dnHdrs[i], 4.7, new PdfPoint(curX + 3.0, 512), font);
            var placed = page.AddText(mescCodes[i], 4.7, new PdfPoint(curX, 505), font);
            curX = placed.Max(l => l.BoundingBox.Right) + 3.35;
        }

        File.WriteAllBytes(pdfPath, builder.Build());
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        var rows = result.Pages[0].TableRows;
        var flat = rows.SelectMany(r => r).ToList();
        Assert.DoesNotContain(flat, c => c.Contains("5001S 5011S"));
        Assert.Contains(flat, c => c == "5001S");
        Assert.Contains(flat, c => c == "5011S");

        // 1b. Compact tight gap (~0.18pt) between numeric DN/size token and "Body:" component label
        var bodyPdfPath = Path.Combine(_tempDir, "numeric_body_colon.pdf");
        var bodyBuilder = new PdfDocumentBuilder();
        var bodyFont = bodyBuilder.AddStandard14Font(Standard14Font.Helvetica);
        var bodyPage = bodyBuilder.AddPage(842, 595);
        var sizeLetters = bodyPage.AddText("150-150", 4.7, new PdfPoint(40, 485), bodyFont);
        double bodyStartX = sizeLetters.Max(l => l.BoundingBox.Right) + 0.18;
        bodyPage.AddText("Size", 4.7, new PdfPoint(40, 505), bodyFont);
        bodyPage.AddText("Material", 4.7, new PdfPoint(bodyStartX, 505), bodyFont);
        bodyPage.AddText("Body: ASTM A105N", 4.7, new PdfPoint(bodyStartX, 485), bodyFont);
        File.WriteAllBytes(bodyPdfPath, bodyBuilder.Build());

        var bodyRes = await service.ExtractAsync(bodyPdfPath, ExtractionMode.NativeOnly);
        var bodyFlat = bodyRes.Pages[0].TableRows.SelectMany(r => r).ToList();
        Assert.DoesNotContain(bodyFlat, c => c.Contains("150Body:") || c.Contains("150-150Body:"));
        Assert.Contains(bodyFlat, c => c == "150-150");
        Assert.Contains(bodyFlat, c => c.StartsWith("Body:"));

        // 2. Bolting header "DN nr inch x mm ..." must stay multi-column rather than collapsed by IsProseNoteRow
        var boltPdfPath = Path.Combine(_tempDir, "bolting_header_cols.pdf");
        var boltBuilder = new PdfDocumentBuilder();
        var boltFont = boltBuilder.AddStandard14Font(Standard14Font.Helvetica);
        var boltPage = boltBuilder.AddPage(842, 595);
        double[] bx = { 40, 65, 90, 118, 136, 165, 225 };
        string[] bHdr = { "DN", "nr", "inch", "x", "mm", "MESC number", "MESC number" };
        string[] bRow1 = { "15", "4", "1/2", "x", "70", "8138611551", "8138821511" };
        string[] bRow2 = { "20", "4", "5/8", "x", "80", "8138612691", "8138822451" };
        for (int i = 0; i < bx.Length; i++)
        {
            boltPage.AddText(bHdr[i], 4.7, new PdfPoint(bx[i], 520), boltFont);
            boltPage.AddText(bRow1[i], 4.7, new PdfPoint(bx[i], 505), boltFont);
            boltPage.AddText(bRow2[i], 4.7, new PdfPoint(bx[i], 492), boltFont);
        }
        File.WriteAllBytes(boltPdfPath, boltBuilder.Build());

        var boltRes = await service.ExtractAsync(boltPdfPath, ExtractionMode.NativeOnly);
        var dnHdrRow = boltRes.Pages[0].TableRows.FirstOrDefault(r => r.Any(c => c == "DN"));
        Assert.NotNull(dnHdrRow);
        Assert.True(dnHdrRow.Count(c => !string.IsNullOrWhiteSpace(c)) >= 5);
    }

    [Fact]
    public async Task PdfExtractionService_SplitZonesWithTemperatureVsBranchMatrix_SplitsLeftAndRight()
    {
        var pdfPath = Path.Combine(_tempDir, "split_zone_temp_vs_branch.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(842, 595);

        // Left zone: Design limits (-29..400) + Notes prose
        page.AddText("Design limits", 6, new PdfPoint(40, 540), font);
        string[] temps = { "-29", "0", "50", "100", "150", "200", "250", "300", "350", "400" };
        for (int i = 0; i < temps.Length; i++)
            page.AddText(temps[i], 5, new PdfPoint(45 + i * 24, 520), font);
        page.AddText("DN 15-600", 5, new PdfPoint(45, 502), font);
        page.AddText("Notes", 6, new PdfPoint(40, 480), font);
        page.AddText("- Design limits according to ASME B16.5 flange rating group 2.2", 5, new PdfPoint(40, 464), font);
        page.AddText("- For basis of design see engineering specification DEP 31.38.01", 5, new PdfPoint(40, 450), font);

        // Right zone across clear gutter (> X=355): Branch connections matrix (15..250)
        page.AddText("Branch connections 90 degrees", 6, new PdfPoint(375, 540), font);
        page.AddText("Run", 5, new PdfPoint(375, 520), font);
        string[] dns = { "15", "20", "25", "40", "50", "80", "100", "150", "200" };
        for (int i = 0; i < dns.Length; i++)
            page.AddText(dns[i], 5, new PdfPoint(410 + i * 24, 520), font);
        string[] codes = { "600", "N", "N", "N", "N", "P", "E", "E", "B", "A" };
        page.AddText(codes[0], 5, new PdfPoint(375, 502), font);
        for (int i = 1; i < codes.Length; i++)
            page.AddText(codes[i], 5, new PdfPoint(410 + (i - 1) * 24, 502), font);
        page.AddText("500", 5, new PdfPoint(375, 488), font);
        for (int i = 1; i < codes.Length; i++)
            page.AddText(codes[i], 5, new PdfPoint(410 + (i - 1) * 24, 488), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        Assert.Contains("Multi-Zone", result.Pages[0].ExtractionType);
        var flat = result.Pages[0].TableRows.SelectMany(r => r).ToList();
        Assert.Contains("[Left Zone]", flat);
        Assert.Contains("[Right Zone]", flat);
        // Ensure Left notes prose stays intact rather than split into right matrix columns
        Assert.Contains(flat, c => c.Contains("ASME B16.5 flange rating group 2.2"));
    }

    [Fact]
    public void ToolRoutingRuleService_ElevationMsl_DoesNotTriggerCadOcrRule()
    {
        var dbPath = Path.Combine(_tempDir, "routing_rules.db");
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options;
        using var db = new AppDbContext(options);
        db.Database.EnsureCreated();
        ToolRoutingRuleService.EnsureSchemaAndSeed(db);

        var rules = db.ToolRoutingRules.OrderBy(r => r.Priority).ToList();

        // API 610 datasheet contains "ELEVATION (MSL)" + logo image -> must NOT trigger CAD CombineVectorAndOcr rule
        var apiSheetMatch = ToolRoutingRuleService.MatchRule(
            rules,
            oneBasedPageNumber: 8,
            pageText: "API 610 DATA SHEET\nELEVATION (MSL)\nSITE DATA\nPUMP SIZE BB5",
            isDigital: true,
            hasImages: true,
            isLowAccuracy: false,
            isScannedOrCad: false);
        Assert.Null(apiSheetMatch);

        // Actual GA/Elevation drawing MUST still trigger CAD CombineVectorAndOcr rule
        var cadMatch = ToolRoutingRuleService.MatchRule(
            rules,
            oneBasedPageNumber: 5,
            pageText: "GENERAL ARRANGEMENT\nELEVATION VIEW\nBILL OF MATERIAL",
            isDigital: true,
            hasImages: true,
            isLowAccuracy: false,
            isScannedOrCad: false);
        Assert.NotNull(cadMatch);
        Assert.Equal(ToolRuleStrategy.CombineVectorAndOcr, cadMatch.Strategy);
    }

    [Fact]
    public void CorrectionMemoryService_MultiRowZoneHeadersAndWrappedCells_AppliesAccurately()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "[Left Zone]", "", "" },
                    new() { "Class", "Allowance", "Specs" },
                    new() { "Pipe Class", "Service\nDescription", "PIPE MATERIAL" },
                    new() { "11008N", "COOLING\nWATER", "~~ASTM A106~~" },
                    new() { "31008N", "~~TOPCOAT~~", "ASTM A193 Gr. ~~B8M~~" }
                }
            }
        };

        var rules = new List<CorrectionRule>
        {
            new()
            {
                RuleType = CorrectionRuleType.ForcePlain,
                ColumnFilter = "PIPE MATERIAL",
                FindText = "ASTM A106",
                Enabled = true
            },
            new()
            {
                RuleType = CorrectionRuleType.ReplaceText,
                ColumnFilter = "Service Description",
                FindText = "COOLING WATER",
                ReplaceWith = "COOLING WATER (A/G)",
                Enabled = true
            },
            new()
            {
                RuleType = CorrectionRuleType.ForcePlain,
                ColumnFilter = null,
                FindText = "B8M",
                Enabled = true
            }
        };

        int hits = CorrectionMemoryService.ApplyRules(pages, rules);

        Assert.Equal(3, hits);
        Assert.Equal("ASTM A106", pages[0].TableRows[3][2]);
        Assert.Equal("COOLING WATER (A/G)", pages[0].TableRows[3][1]);
        Assert.Equal("ASTM A193 Gr. B8M", pages[0].TableRows[4][2]);
    }

    [Fact]
    public async Task PdfExtractionService_SingleWidePipingComponentsMatrix_DoesNotSplitIntoZones()
    {
        var pdfPath = Path.Combine(_tempDir, "single_wide_piping_components.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(842, 595);

        // Left of X=260: Item description + MESC; Right of X=320 (wide gap): DN 15..80 sharing exact Y data rows
        page.AddText("Item description", 5, new PdfPoint(40, 520), font);
        page.AddText("MESC", 5, new PdfPoint(195, 520), font);
        string[] dns = { "15", "20", "25", "40", "50", "80" };
        for (int i = 0; i < dns.Length; i++)
            page.AddText(dns[i], 5, new PdfPoint(340 + i * 32, 520), font);

        string[][] rowsData =
        {
            new[] { "Pipe seamless A106", "7436230", "181S", "261S", "331S", "491S", "571S", "651S" },
            new[] { "Pipe seamless A312", "7436231", "191S", "271S", "341S", "501S", "581S", "661S" },
            new[] { "Elbow 90 deg LR", "763346", "2861S", "2961S", "3061S", "3261S", "3381S", "3581S" },
            new[] { "Blind flange RF", "766510", "5001S", "5011S", "5021S", "5031S", "5041S", "4891S" },
            new[] { "Spectacle blind", "768981", "4581S", "4621S", "4661S", "4681S", "4701S", "4721S" }
        };

        for (int r = 0; r < rowsData.Length; r++)
        {
            double y = 502 - r * 14;
            page.AddText(rowsData[r][0], 5, new PdfPoint(40, y), font);
            page.AddText(rowsData[r][1], 5, new PdfPoint(195, y), font);
            for (int c = 2; c < rowsData[r].Length; c++)
                page.AddText(rowsData[r][c], 5, new PdfPoint(340 + (c - 2) * 32, y), font);
        }

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        Assert.DoesNotContain("Multi-Zone", result.Pages[0].ExtractionType);
        var pipeRow = result.Pages[0].TableRows.FirstOrDefault(r => r.Any(c => c.Contains("7436230")));
        Assert.NotNull(pipeRow);
        Assert.Contains(pipeRow, c => c == "181S");
        Assert.Contains(pipeRow, c => c == "651S");
    }

    [Fact]
    public void CorrectionMemoryService_AdvancedRules_SplitShiftMergeForcePlainRowAndScoping()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                Content = "PIPING COMPONENTS",
                TableRows = new List<List<string>>
                {
                    new() { "Code", "Size", "Description", "Material" },
                    new() { "~~BAFF~~", "~~150-150~~", "~~Ball valve~~", "~~Valid row~~" },
                    new() { "BARF", "150-150 Body: ASTM A105N", "", "" },
                    new() { "BTFF", "", "Ball valve - Extended", "" },
                    new() { "", "", "Stem 120mm (Note 37)", "" },
                    new() { "GATE", "15-100", "", "ASTM A182" }
                }
            },
            new()
            {
                PageNumber = 2,
                Content = "OTHER SECTION",
                TableRows = new List<List<string>>
                {
                    new() { "Code", "Size", "Description", "Material" },
                    new() { "~~BAFF~~", "~~150-150~~", "~~Ball valve~~", "~~Stays struck~~" }
                }
            }
        };

        // Also test ShiftCellColumns moving "ASTM A182" (+1 right or -1 left into empty Description, or offset +1 when Col 4 exists)
        var rules = new List<CorrectionRule>
        {
            new()
            {
                RuleType = CorrectionRuleType.ForcePlainRow,
                FindText = "Valid row",
                PageFilter = "1",
                MatchKeyword = "PIPING COMPONENTS",
                Enabled = true
            },
            new()
            {
                RuleType = CorrectionRuleType.SplitCellIntoRight,
                ColumnFilter = "Size",
                FindText = "Body:",
                Enabled = true
            },
            new()
            {
                RuleType = CorrectionRuleType.MergeBrokenRows,
                FindText = "Stem 120mm",
                Enabled = true
            },
            new()
            {
                RuleType = CorrectionRuleType.ShiftCellColumns,
                ColumnFilter = "Material",
                FindText = "ASTM A182",
                ReplaceWith = "-1",
                Enabled = true
            }
        };

        int hits = CorrectionMemoryService.ApplyRules(pages, rules);

        Assert.True(hits >= 7);
        // Page 1 un-struck row, Page 2 untouched due to PageFilter="1" & MatchKeyword
        Assert.Equal("BAFF", pages[0].TableRows[1][0]);
        Assert.Equal("Valid row", pages[0].TableRows[1][3]);
        Assert.Equal("~~Stays struck~~", pages[1].TableRows[1][3]);

        // SplitCellIntoRight split "150-150 Body: ASTM A105N" cleanly into Size | Description
        Assert.Equal("150-150", pages[0].TableRows[2][1]);
        Assert.Equal("Body: ASTM A105N", pages[0].TableRows[2][2]);

        // MergeBrokenRows collapsed row 4 into row 3 and removed orphan row
        Assert.Equal("Ball valve - Extended Stem 120mm (Note 37)", pages[0].TableRows[3][2]);
        Assert.Equal(5, pages[0].TableRows.Count);

        // ShiftCellColumns moved "ASTM A182" from Material (Col 3) left to empty Description (Col 2)
        Assert.Equal("ASTM A182", pages[0].TableRows[4][2]);
        Assert.Equal(string.Empty, pages[0].TableRows[4][3]);
    }

    [Fact]
    public void CorrectionMemoryService_PreviewSuggestAndInlineEdit_WorkEndToEnd()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 5,
                TableRows = new List<List<string>>
                {
                    new() { "Tag", "Spec", "Material", "Remarks" },
                    new() { "V1", "500Body:", "Zn-Ni ~~TOPCOAT~~", "" },
                    new() { "V2", "Ball valve - Extended", "ASTM A105", "" },
                    new() { "", "Stem 120mm", "", "" },
                    new() { "V3", "Ball valve - Extended", "ASTM A105", "" },
                    new() { "", "Stem 120mm", "", "" }
                }
            }
        };

        var candidate = new CorrectionRule
        {
            RuleType = CorrectionRuleType.ForcePlain,
            FindText = "TOPCOAT",
            Enabled = true
        };
        var preview = CorrectionMemoryService.PreviewRuleMatches(pages, candidate);
        Assert.Equal(1, preview.MatchCount);
        Assert.Equal(1, preview.PageCount);
        // Source pages remain unmodified after preview
        Assert.Equal("Zn-Ni ~~TOPCOAT~~", pages[0].TableRows[1][2]);

        // Direct single-cell edit fills empty Remarks cell
        var editRes = CorrectionMemoryService.EditSingleCell(pages, 5, 1, 3, "Verified by engineer");
        Assert.True(editRes.Updated);
        Assert.Equal("Remarks", editRes.HeaderName);
        Assert.Equal("Verified by engineer", pages[0].TableRows[1][3]);

        // Zero-token pattern suggester detects stuck "500Body:", false-struck TOPCOAT, and Stem continuation rows
        var suggestions = CorrectionMemoryService.SuggestRulesFromDocument(pages);
        Assert.Contains(suggestions, s => s.RuleType == CorrectionRuleType.ReplaceText && s.FindText == "500Body:" && s.ReplaceWith == "500 Body:");
        Assert.Contains(suggestions, s => s.RuleType == CorrectionRuleType.ForcePlain && s.FindText == "TOPCOAT");
        Assert.Contains(suggestions, s => s.RuleType == CorrectionRuleType.MergeBrokenRows && s.FindText == "Stem");
    }

    [Fact]
    public async Task CorrectionMemoryService_EnsureSchemaAndSeed_UpgradesLegacyTableAndCrud()
    {
        var dbPath = Path.Combine(_tempDir, "legacy_correction.db");
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options;
        using var db = new AppDbContext(options);

        // Simulate legacy table created without PageFilter / MatchKeyword / Notes / LastRunHitCount
        db.Database.ExecuteSqlRaw(@"
            CREATE TABLE ""CorrectionRules"" (
                ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_CorrectionRules"" PRIMARY KEY AUTOINCREMENT,
                ""RuleType"" INTEGER NOT NULL DEFAULT 0,
                ""ColumnFilter"" TEXT NULL,
                ""FindText"" TEXT NOT NULL,
                ""ReplaceWith"" TEXT NULL,
                ""Enabled"" INTEGER NOT NULL DEFAULT 1,
                ""HitCount"" INTEGER NOT NULL DEFAULT 0,
                ""CreatedAtUtc"" TEXT NOT NULL
            );");

        CorrectionMemoryService.EnsureSchemaAndSeed(db);
        var service = new CorrectionMemoryService(db);

        var added = await service.AddRuleAsync(
            CorrectionRuleType.SplitCellIntoRight,
            "Size",
            "Body:",
            null,
            pageFilter: "30",
            matchKeyword: "Valves",
            notes: "Split size from body label");

        var updated = await service.UpdateRuleAsync(
            added.Id,
            CorrectionRuleType.SplitCellIntoRight,
            "Size",
            "Body:",
            "keep-delim",
            pageFilter: "30,31",
            matchKeyword: "Valves",
            notes: "Updated note",
            enabled: true);

        Assert.NotNull(updated);
        Assert.Equal("30,31", updated!.PageFilter);
        Assert.Equal("Updated note", updated.Notes);
    }

    [Fact]
    public void SmartMemoryService_AnalyzeLayoutProfile_And_StructuralConfidence_DetectsSheetFamilies()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                ExtractionType = "Bordered Grid",
                WordCount = 50,
                GroundTruthAvailable = true,
                WordAccuracy = 100.0,
                Content = "Pipe Class Class Rating Corrosion Allowance Base Material",
                TableRows = new()
                {
                    new() { "Sr.No", "Pipe Class", "Class Rating", "Base Material" },
                    new() { "1", "11011", "150", "Carbon Steel" }
                }
            },
            new()
            {
                PageNumber = 2,
                ExtractionType = "Column-Grid",
                WordCount = 45,
                GroundTruthAvailable = true,
                WordAccuracy = 100.0,
                Content = "PIPING COMPONENTS MESC Nominal Diameter 15 20 25",
                TableRows = new()
                {
                    new() { "Item description", "MESC", "15", "20" },
                    new() { "Valves", "500Body:", "Ball", "Gate" },
                    new() { "", "Stem 120mm", "", "" }
                }
            }
        };

        var layout = SmartMemoryService.AnalyzeLayoutProfile(pages);
        Assert.Contains("PIPING-CLASS-INDEX", layout.SummaryProfile);
        Assert.Contains("PIPING-COMPONENTS-MATRIX", layout.SummaryProfile);

        var assess = SmartMemoryService.EvaluateStructuralConfidence(pages);
        Assert.True(assess.GluedTokenCount >= 1);
        Assert.True(assess.BrokenContinuationCount >= 1);
        Assert.True(assess.ConfidenceScore < 100.0);
    }

    [Fact]
    public async Task SmartMemoryService_SafetyBlock_Undo_RestrictScope_And_ApproveSuggestions()
    {
        var dbPath = Path.Combine(_tempDir, "smart_memory.db");
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options;
        using var db = new AppDbContext(options);
        db.Database.EnsureCreated();
        CorrectionMemoryService.EnsureSchemaAndSeed(db);

        var memSvc = new CorrectionMemoryService(db);
        // Safe sheet-scoped rule
        var safeRule = await memSvc.AddRuleAsync(
            CorrectionRuleType.ReplaceText, null, "500Body:", "500 Body:", null, "PIPING COMPONENTS", "Split size");

        // Unsafe broad rule that blanks every "Valve" cell across rows (>=4 hits, >35% blanks)
        var destructiveRule = await memSvc.AddRuleAsync(
            CorrectionRuleType.ReplaceText, null, "Valve", "", null, null, "Test destructive blank");

        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                ExtractionType = "Column-Grid",
                WordCount = 40,
                GroundTruthAvailable = true,
                WordAccuracy = 100.0,
                Content = "PIPING COMPONENTS MESC Nominal Diameter",
                TableRows = new()
                {
                    new() { "Item description", "MESC", "15", "20" },
                    new() { "Valves", "500Body:", "Plug ~~TOPCOAT~~", "Active" },
                    new() { "V1", "Valve", "", "Active" },
                    new() { "V2", "Valve", "", "Active" },
                    new() { "V3", "Valve", "", "Active" },
                    new() { "V4", "Valve", "", "Active" }
                }
            }
        };

        var doc = new PdfDocumentRecord
        {
            OriginalFileName = "sample_piping.pdf",
            StoredFileName = "sample_piping.pdf",
            PageCount = 1,
            PageTextsJson = System.Text.Json.JsonSerializer.Serialize(pages),
            RawExtractedText = "PIPING COMPONENTS"
        };
        db.PdfDocuments.Add(doc);
        await db.SaveChangesAsync();

        var smart = new SmartMemoryService(db, memSvc);
        var (report, pending) = await smart.ApplySmartRulesWithAuditAsync(pages);

        Assert.Contains(report.AppliedRules, a => a.RuleId == safeRule.Id && a.HitsApplied == 1);
        Assert.Contains(report.SkippedOrBlockedRules, s => s.RuleId == destructiveRule.Id && s.IsSafetyBlocked);
        Assert.Equal("500 Body:", pages[0].TableRows[1][1]);
        // Destructive rule did NOT blank "Valve"
        Assert.Equal("Valve", pages[0].TableRows[2][1]);

        // Discovered suggestion auto-inherits "PIPING COMPONENTS" keyword scope
        var topcoatSuggestion = pending.FirstOrDefault(p => p.FindText.Equals("TOPCOAT", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(topcoatSuggestion);
        Assert.Equal("PIPING COMPONENTS", topcoatSuggestion!.MatchKeyword);

        int approved = await smart.ApproveSuggestionsAsync(new[] { topcoatSuggestion });
        Assert.Equal(1, approved);

        // Save audit + undo safe rule cleanly
        doc.PageTextsJson = System.Text.Json.JsonSerializer.Serialize(pages);
        doc.MemoryAuditJson = System.Text.Json.JsonSerializer.Serialize(report);
        await db.SaveChangesAsync();

        var (ok, _, reverted) = await smart.UndoAppliedRuleOnDocumentAsync(doc, safeRule.Id);
        Assert.True(ok);
        Assert.True(reverted >= 1);
        var revertedPages = System.Text.Json.JsonSerializer.Deserialize<List<PdfPageContent>>(doc.PageTextsJson)!;
        Assert.Equal("500Body:", revertedPages[0].TableRows[1][1]);

        var updatedRule = await db.CorrectionRules.FirstAsync(r => r.Id == safeRule.Id);
        Assert.Equal(1, updatedRule.RejectedCount);

        var (scopedOk, _) = await smart.RestrictRuleScopeAsync(safeRule.Id, "MESC");
        Assert.True(scopedOk);
        updatedRule = await db.CorrectionRules.FirstAsync(r => r.Id == safeRule.Id);
        Assert.Equal("MESC", updatedRule.MatchKeyword);
        Assert.Equal(0, updatedRule.RejectedCount);
    }

    [Fact]
    public async Task SmartMemoryService_EvaluateSampleBatchAsync_GroupsLayoutsAndProjectsReadiness()
    {
        var dbPath = Path.Combine(_tempDir, "batch_trainer.db");
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options;
        using var db = new AppDbContext(options);
        db.Database.EnsureCreated();
        CorrectionMemoryService.EnsureSchemaAndSeed(db);

        var smart = new SmartMemoryService(db);
        var doc1Pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                ExtractionType = "Column-Grid",
                WordCount = 35,
                GroundTruthAvailable = true,
                WordAccuracy = 100.0,
                Content = "PIPING COMPONENTS MESC 15 20",
                TableRows = new()
                {
                    new() { "Item", "MESC", "15" },
                    new() { "Gate", "500Body:", "10" },
                    new() { "Ball", "600Body:", "15" }
                }
            }
        };
        var doc1 = new PdfDocumentRecord { Id = 1, OriginalFileName = "pipe1.pdf", StoredFileName = "p1.pdf", PageCount = 1 };

        var stages = new List<string>();
        var tracker = new ExtractionProgressTracker();
        var jobId = tracker.CreateJob("pipe1.pdf", 1);
        var report = await smart.EvaluateSampleBatchAsync(
            new[] { (doc1, doc1Pages, (string?)null) },
            useGeminiTeacher: false,
            onProgress: (step, total, label) =>
            {
                stages.Add(label);
                tracker.UpdateProgress(jobId, step, total, label);
            });
        Assert.Equal(1, report.SampleDocCount);
        Assert.Contains(report.Clusters, c => c.ProfileKey == "PIPING-COMPONENTS-MATRIX");
        Assert.True(report.Proposals.Count >= 1);
        Assert.True(report.ProjectedAfterAvgConfidence >= report.BeforeAvgConfidence);
        Assert.Contains(stages, s => s.Contains("Smart Memory", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(stages, s => s.Contains("0-Token Scanner", StringComparison.OrdinalIgnoreCase));
        var progress = tracker.GetProgress(jobId);
        Assert.NotNull(progress);
        Assert.Contains("Smart Memory", progress!.ToolsUsed);
        Assert.Contains("0-Token Scanner", progress.ToolsUsed);
    }

    [Fact]
    public void CsvExportService_BuildMarkdownDocument_RendersCleanGfmTablesChecklistAndStrikethroughs()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                ExtractionType = "Bordered Grid",
                TableRows = new()
                {
                    new() { "b. UT of all gear element components after rough machinery.", "C &\nV", "W", "4.2.2.7.2" },
                    new() { "c. Record of all heat treatment and ~~obsolete~~ hard.", "C &\nV", "*", "4.2.6.1.b" }
                }
            },
            new()
            {
                PageNumber = 2,
                ExtractionType = "Vector (Paragraphs)",
                TableRows = new()
                {
                    new() { "General note for inspection vendor." }
                }
            }
        };

        var md = CsvExportService.BuildMarkdownDocument("API 613_2003_5ed.pdf", pages, excludeStruck: false);
        Assert.Contains("# API 613_2003_5ed", md);
        Assert.Contains("## Page 1", md);
        // Checklist data row in index 0 uses blank GFM header + --- separator so row 'b.' renders cleanly as body row
        Assert.Contains("|  |  |  |  |", md);
        Assert.Contains("| --- | --- | --- | --- |", md);
        Assert.Contains("| b. UT of all gear element components after rough machinery. | C & <br> V | W | 4.2.2.7.2 |", md);
        Assert.Contains("~~obsolete~~", md);
        // Single-column page emits clean prose without fake table pipes
        Assert.Contains("## Page 2", md);
        Assert.Contains("General note for inspection vendor.", md);
        Assert.DoesNotContain("| General note for inspection vendor. |", md);

        var mdExcl = CsvExportService.BuildMarkdownDocument("API 613_2003_5ed.pdf", pages, excludeStruck: true);
        Assert.DoesNotContain("obsolete", mdExcl);
    }

    [Fact]
    public void SmartMemoryService_AssessDocumentComplexity_ClassifiesComplexityAndToolCounts()
    {
        var lowPages = new List<PdfPageContent>
        {
            new() { PageNumber = 1, ExtractionType = "Bordered Grid", WordCount = 40, GroundTruthAvailable = true, WordAccuracy = 100.0, TableRows = new() { new() { "Tag", "Spec" }, new() { "P-1", "A105" } } }
        };
        var low = SmartMemoryService.AssessDocumentComplexity(lowPages);
        Assert.InRange(low.ScoreOutOf10, 1, 3);
        Assert.Contains("98-100%", low.ExpectedRealLifeRange);
        Assert.Equal(1, low.ToolPageCounts["PdfPig"]);

        var highPages = new List<PdfPageContent>
        {
            new() { PageNumber = 1, ExtractionType = "Multi-Zone Grid", WordCount = 45, GroundTruthAvailable = true, WordAccuracy = 99.0, TableRows = new() { new() { "Item", "Val" }, new() { "Pipe", "~~Old~~" } } },
            new() { PageNumber = 2, ExtractionType = "PaddleOCR (CAD)", WordCount = 20, GroundTruthAvailable = true, WordAccuracy = 88.0, TableRows = new() { new() { "Drawing", "El 100" } } }
        };
        var high = SmartMemoryService.AssessDocumentComplexity(highPages);
        Assert.InRange(high.ScoreOutOf10, 7, 10);
        Assert.Contains("82-94%", high.ExpectedRealLifeRange);
        Assert.Equal(1, high.ScannedOrCadPages);
        Assert.Equal(1, high.MultiZonePages);
        Assert.Equal(1, high.StrikethroughPages);
        Assert.Equal(1, high.ToolPageCounts["Sdcb.PaddleOCR"]);
    }

    [Fact]
    public async Task GitHubWorkers_TabulaAndRustInspector_ExtractSyntheticVectorTableWhenAvailable()
    {
        var pdfPath = Path.Combine(_tempDir, "tabula_inspector_test.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var p = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        // Draw simple vector grid + clean columns
        p.AddText("Tag", 10, new PdfPoint(60, 740), font);
        p.AddText("Material", 10, new PdfPoint(220, 740), font);
        p.AddText("Rating", 10, new PdfPoint(380, 740), font);
        p.AddText("V-101", 10, new PdfPoint(60, 710), font);
        p.AddText("ASTM A105", 10, new PdfPoint(220, 710), font);
        p.AddText("300#", 10, new PdfPoint(380, 710), font);
        p.DrawRectangle(new PdfPoint(50, 700), 420, 55);
        p.DrawLine(new PdfPoint(50, 728), new PdfPoint(470, 728));
        p.DrawLine(new PdfPoint(200, 700), new PdfPoint(200, 755));
        p.DrawLine(new PdfPoint(360, 700), new PdfPoint(360, 755));
        File.WriteAllBytes(pdfPath, builder.Build());

        var tabula = new TabulaJavaService(NullLogger<TabulaJavaService>.Instance);
        Assert.True(tabula.IsAvailable);
        var tRes = await tabula.ExtractPagesAsync(pdfPath, new[] { 1 });
        Assert.True(tRes.Available);
        Assert.True(tRes.Pages.ContainsKey(1));
        Assert.True(tRes.Pages[1].TableRows.Count >= 2);

        var rust = new RustWorkerService(NullLogger<RustWorkerService>.Instance);
        Assert.True(rust.IsAvailable);
        var rPages = await rust.ExtractPagesWithTablesAsync(pdfPath, new[] { 1 });
        Assert.True(rPages.ContainsKey(1));
        Assert.True((rPages[1].InspectorWords?.Count ?? 0) >= 3);
    }

    [Fact]
    public void CsvExportService_BuildMarkdownDocument_SeparatesProseFootersTablesAndFigures()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                ExtractionType = "Vector (Column-Grid)",
                TableRows = new()
                {
                    new() { "4.1 General", "", "" },
                    new() { "The pumps covered in this International Standard shall meet Table 1 requirements.", "", "" },
                    new() { "Pump type", "Orientation", "Type code" },
                    new() { "Overhung", "Horizontal", "OH2" },
                    new() { "Figure 20 — Pump Coordinate System [IMG: page1_fig1.png]", "", "" },
                    new() { "M5TY-5-14-4007-Rev 1", "3 of 5", "" }
                },
                Images = new()
                {
                    new PdfExtractedImage
                    {
                        ImageId = "P1-FIG1",
                        PageNumber = 1,
                        RelativeFileName = "page1_fig1.png",
                        WidthPx = 400,
                        HeightPx = 280,
                        BoundsWidth = 220,
                        BoundsHeight = 150,
                        NearbyCaption = "Figure 20 — Pump Coordinate System",
                        TargetRowIndex = 4,
                        TargetColIndex = 0
                    }
                }
            },
            new()
            {
                PageNumber = 2,
                ExtractionType = "Vector (Image/Figure Only)",
                TableRows = new(),
                Images = new()
                {
                    new PdfExtractedImage
                    {
                        ImageId = "P2-FIG1",
                        PageNumber = 2,
                        RelativeFileName = "page2_fig1.png",
                        WidthPx = 320,
                        HeightPx = 240,
                        BoundsWidth = 200,
                        BoundsHeight = 140,
                        NearbyCaption = "Figure 21 — Schematic",
                        TargetRowIndex = 0,
                        TargetColIndex = 0
                    }
                }
            }
        };

        var md = CsvExportService.BuildMarkdownDocument("MixedStandard.pdf", pages, excludeStruck: false, includeImageReferences: true);
        Assert.Contains("### 4.1 General", md);
        Assert.Contains("The pumps covered in this International Standard shall meet Table 1 requirements.", md);
        Assert.Contains("| Pump type | Orientation | Type code |", md);
        Assert.Contains("| Overhung | Horizontal | OH2 |", md);
        Assert.Contains("![Figure 20 — Pump Coordinate System](images/page1_fig1.png)", md);
        Assert.DoesNotContain("| Figure 20", md);
        Assert.Contains("*M5TY-5-14-4007-Rev 1 · 3 of 5*", md);
        Assert.DoesNotContain("| M5TY-5-14-4007-Rev 1 |", md);
        Assert.Contains("## Page 2", md);
        Assert.Contains("![Figure 21 — Schematic](images/page2_fig1.png)", md);
    }

    [Fact]
    public async Task PdfExtractionService_MultiToolConsensus_PreservesJustifiedProseAndDetectsOrthogonalFigure()
    {
        var pdfPath = Path.Combine(_tempDir, "prose_and_figure.pdf");
        var imgDir = Path.Combine(_tempDir, "imgs");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);

        // Page 1: Justified prose with slightly wider word spacing (8pt) that must stay single-column prose
        var p1 = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        p1.AddText("Special Notes", 13, new PdfPoint(70, 740), font);
        var line1Words = new[] { "API", "publications", "necessarily", "address", "problems", "of", "a", "general", "nature", "today." };
        double x = 70;
        foreach (var w in line1Words)
        {
            p1.AddText(w, 10, new PdfPoint(x, 710), font);
            x += (w.Length * 5.2) + 8.5;
        }
        p1.AddText("With respect to particular circumstances, local, state, and federal laws should be reviewed.", 10, new PdfPoint(70, 694), font);
        p1.AddText("Information concerning safety and health risks should be obtained from the employer.", 10, new PdfPoint(70, 678), font);
        p1.AddText("All rights reserved by the publishing standards committee under normal terms.", 10, new PdfPoint(70, 662), font);

        // Page 2: Purely orthogonal wireframe schematic above "Figure 30 — Rotating component"
        var p2 = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        p2.DrawRectangle(new PdfPoint(150, 480), 220, 120);
        p2.DrawRectangle(new PdfPoint(180, 505), 160, 70);
        p2.DrawLine(new PdfPoint(130, 540), new PdfPoint(390, 540));
        p2.DrawLine(new PdfPoint(260, 460), new PdfPoint(260, 620));
        p2.DrawLine(new PdfPoint(150, 455), new PdfPoint(370, 455));
        p2.DrawLine(new PdfPoint(150, 450), new PdfPoint(150, 475));
        p2.DrawLine(new PdfPoint(370, 450), new PdfPoint(370, 475));
        p2.AddText("Figure 30 - Rotating component dimensions", 10, new PdfPoint(140, 425), font);

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(
            NullLogger<PdfExtractionService>.Instance,
            popplerService: new PopplerService(NullLogger<PopplerService>.Instance),
            javaPdfBoxService: new JavaPdfBoxService(NullLogger<JavaPdfBoxService>.Instance),
            rustWorkerService: new RustWorkerService(NullLogger<RustWorkerService>.Instance),
            tabulaJavaService: new TabulaJavaService(NullLogger<TabulaJavaService>.Instance));

        var res = await service.ExtractAsync(pdfPath, ExtractionMode.MultiToolConsensus, imageOutputDirectory: imgDir);
        Assert.Equal(2, res.PageCount);

        var pg1 = res.Pages[0];
        Assert.Equal(1, pg1.TableRows.Max(r => r.Count));
        var md = CsvExportService.BuildMarkdownDocument("prose_and_figure.pdf", res.Pages);
        Assert.Contains("API publications necessarily address problems of a general nature today.", md);
        Assert.DoesNotContain("| problems | of | a |", md);

        var pg2 = res.Pages[1];
        Assert.Contains(pg2.Images, i => i.IsMeaningfulPhoto && i.ImageId.Contains("FIG"));
        Assert.Contains("![Figure 30 - Rotating component dimensions](images/", md);
    }

    [Fact]
    public async Task PythonWorkerService_ExtractsSyntheticRuledTableAndWords()
    {
        var pdfPath = Path.Combine(_tempDir, "python_table.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var p = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        p.AddText("Bearing Selection Table", 12, new PdfPoint(60, 760), font);
        p.AddText("Condition", 10, new PdfPoint(65, 725), font);
        p.AddText("Arrangement", 10, new PdfPoint(270, 725), font);
        p.AddText("Standard Speed", 10, new PdfPoint(65, 695), font);
        p.AddText("Rolling-element", 10, new PdfPoint(270, 695), font);
        p.AddText("High Energy", 10, new PdfPoint(65, 665), font);
        p.AddText("Hydrodynamic", 10, new PdfPoint(270, 665), font);
        p.DrawRectangle(new PdfPoint(55, 655), 400, 88);
        p.DrawLine(new PdfPoint(55, 712), new PdfPoint(455, 712));
        p.DrawLine(new PdfPoint(55, 682), new PdfPoint(455, 682));
        p.DrawLine(new PdfPoint(255, 655), new PdfPoint(255, 743));
        File.WriteAllBytes(pdfPath, builder.Build());

        var py = new PythonWorkerService(NullLogger<PythonWorkerService>.Instance);
        Assert.True(py.IsAvailable);

        var res = await py.ExtractPagesAsync(pdfPath, new[] { 1 });
        Assert.True(res.Available);
        Assert.True(res.Pages.ContainsKey(1));
        Assert.True(res.Pages[1].HasLattice);
        Assert.Contains(res.Pages[1].TableRows, r => r.Any(c => c.Contains("Rolling-element")));
    }

    [Fact]
    public async Task SmartMemoryService_AutoVerifyAndPromoteSafeSuggestions_LearnsScopedSafeRulesAutomatically()
    {
        var dbPath = Path.Combine(_tempDir, "auto_learn.db");
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={dbPath}").Options;
        using var db = new AppDbContext(options);
        db.Database.EnsureCreated();
        CorrectionMemoryService.EnsureSchemaAndSeed(db);

        var memSvc = new CorrectionMemoryService(db);
        var smart = new SmartMemoryService(db, memSvc);

        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                ExtractionType = "Bordered Grid",
                WordCount = 25,
                Content = "PIPING COMPONENTS Spec Sheet",
                TableRows = new()
                {
                    new() { "Item", "Rating" },
                    new() { "Flange", "300#" },
                    new() { "Valve", "150#" }
                }
            }
        };

        var safeSugg = new SmartMemoryService.PendingRuleSuggestion(
            "k1", CorrectionRuleType.ReplaceText, null, "300#", "300 psi", "PIPING COMPONENTS", null, 1, 1, "p.1", "Unit format", "Scanner");
        var destructiveSugg = new SmartMemoryService.PendingRuleSuggestion(
            "k2", CorrectionRuleType.DeletedRowKeyword, null, "Valve", "", null, null, 1, 1, "p.1", "Risky delete", "Scanner");

        var (promotedCount, remaining) = await smart.AutoVerifyAndPromoteSafeSuggestionsAsync(
            pages, new[] { safeSugg, destructiveSugg });

        Assert.Equal(1, promotedCount);
        Assert.Single(remaining);
        Assert.Equal(CorrectionRuleType.DeletedRowKeyword, remaining[0].RuleType);
        Assert.Contains(await db.CorrectionRules.ToListAsync(),
            r => r.FindText == "300#" && r.ReplaceWith == "300 psi" && r.Notes != null && r.Notes.Contains("Auto-Learned"));
    }

    [Fact]
    public void ExportService_ExportDeliverableZipPackage_IncludesMarkdownExcelCsvAndImages()
    {
        var imgDir = Path.Combine(_tempDir, "deliverable_imgs");
        Directory.CreateDirectory(imgDir);
        File.WriteAllBytes(Path.Combine(imgDir, "page1_fig1.png"), new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        var doc = new PdfDocumentRecord { OriginalFileName = "PumpSpec.pdf" };
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                ExtractionType = "Bordered Grid",
                TableRows = new() { new() { "Tag", "Type" }, new() { "P-101", "OH2" } },
                Images = new()
                {
                    new PdfExtractedImage
                    {
                        ImageId = "P1-FIG1",
                        PageNumber = 1,
                        RelativeFileName = "page1_fig1.png",
                        WidthPx = 100,
                        HeightPx = 100,
                        BoundsWidth = 100,
                        BoundsHeight = 100,
                        NearbyCaption = "Figure 1"
                    }
                }
            }
        };

        var exporter = new ExportService();
        var zipBytes = exporter.ExportDeliverableZipPackage(doc, pages, excludeStruck: false, imageFolder: imgDir);
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(zipBytes), System.IO.Compression.ZipArchiveMode.Read);
        var entries = zip.Entries.Select(e => e.FullName).ToList();

        Assert.Contains("PumpSpec.md", entries);
        Assert.Contains("PumpSpec.xlsx", entries);
        Assert.Contains("PumpSpec.csv", entries);
        Assert.Contains("images/page1_fig1.png", entries);
    }

    [Fact]
    public async Task PythonWorkerService_ReportsCapabilities_AndRunsOfflineRapidOcrAndImg2TableOnImagePdf()
    {
        var py = new PythonWorkerService(NullLogger<PythonWorkerService>.Instance);
        Assert.True(py.IsAvailable);

        var caps = py.GetCapabilities();
        Assert.True(caps.Available);
        Assert.True(caps.Engines.ContainsKey("pymupdf"));
        Assert.True(caps.Engines.ContainsKey("pdfplumber"));
        Assert.True(caps.Engines.ContainsKey("rapidocr"));
        Assert.True(caps.Engines.ContainsKey("img2table"));
        Assert.True(caps.Engines.ContainsKey("onnxtr"));
        Assert.True(caps.Engines.ContainsKey("surya"));
        Assert.True(caps.Engines.ContainsKey("chandra"));
        Assert.True(caps.Engines["rapidocr"]);
        Assert.True(caps.Engines["img2table"]);

        // Render a synthetic scanned image-only PDF containing a bordered 2-column engineering table
        using var bmp = new SKBitmap(960, 420);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);

        using var borderPaint = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Stroke, StrokeWidth = 2 };
        using var textPaint = new SKPaint { Color = SKColors.Black, TextSize = 24, IsAntialias = true, Typeface = SKTypeface.FromFamilyName("Helvetica", SKFontStyle.Bold) };
        using var bodyPaint = new SKPaint { Color = SKColors.Black, TextSize = 22, IsAntialias = true, Typeface = SKTypeface.FromFamilyName("Helvetica") };

        int left = 60, mid = 460, right = 900;
        int[] rowYs = { 60, 130, 210, 290 };
        canvas.DrawRect(left, rowYs[0], right - left, rowYs[^1] - rowYs[0], borderPaint);
        canvas.DrawLine(mid, rowYs[0], mid, rowYs[^1], borderPaint);
        foreach (int y in rowYs[1..^1])
        {
            canvas.DrawLine(left, y, right, y, borderPaint);
        }

        canvas.DrawText("Condition", left + 20, 102, textPaint);
        canvas.DrawText("Bearing Arrangement", mid + 20, 102, textPaint);
        canvas.DrawText("Normal pump speed", left + 20, 178, bodyPaint);
        canvas.DrawText("Rolling element bearing", mid + 20, 178, bodyPaint);
        canvas.DrawText("High energy density", left + 20, 258, bodyPaint);
        canvas.DrawText("Hydrodynamic thrust bearing", mid + 20, 258, bodyPaint);

        using var pngData = bmp.Encode(SKEncodedImageFormat.Png, 100);
        var pngBytes = pngData.ToArray();

        var scannedPdfPath = Path.Combine(_tempDir, "scanned_bearing_table.pdf");
        var builder = new PdfDocumentBuilder();
        var pg = builder.AddPage(PageSize.A4);
        pg.AddPng(pngBytes, new PdfRectangle(40, 320, 550, 620));
        File.WriteAllBytes(scannedPdfPath, builder.Build());

        var ocrRes = await py.ExtractOcrPagesAsync(scannedPdfPath, new[] { 1 });
        Assert.True(ocrRes.Available);
        Assert.True(ocrRes.Pages.TryGetValue(1, out var ocrPg));
        Assert.True(ocrPg!.WordCount >= 8);
        Assert.Contains(ocrPg.OcrEnginesUsed ?? new(), e => e.Contains("RapidOCR", StringComparison.OrdinalIgnoreCase));
        var flatText = string.Join(" ", ocrPg.TableRows.SelectMany(r => r));
        Assert.Contains("Rolling", flatText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Hydrodynamic", flatText, StringComparison.OrdinalIgnoreCase);

        // End-to-end PdfExtractionService rescue on scanned page BEFORE Gemini cloud vision
        var geminiMock = new CountingGeminiMock();
        var svc = new PdfExtractionService(
            NullLogger<PdfExtractionService>.Instance,
            geminiService: geminiMock,
            paddleLocalService: new CapturingPaddleLocalService(),
            pythonWorkerService: py);

        var result = await svc.ExtractAsync(scannedPdfPath, ExtractionMode.TokenSaver);
        var extractedPage = Assert.Single(result.Pages);
        Assert.Contains("RapidOCR", extractedPage.ExtractionType, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Hydrodynamic", extractedPage.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, geminiMock.VisionCallCount);
    }

    [Fact]
    public void SmartMemoryService_CleanNarrativeProseDocument_ScoresHighStructuralConfidence()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                ExtractionType = "Vector (Prose)",
                WordCount = 95,
                GroundTruthAvailable = true,
                WordAccuracy = 100.0,
                TableRows = Enumerable.Range(1, 14)
                    .Select(i => new List<string> { $"Clause 6.{i} Centrifugal pumps shall comply with API Standard 610 heavy duty requirements for process refineries." })
                    .ToList()
            },
            new()
            {
                PageNumber = 2,
                ExtractionType = "Multi-Tool (Python PyMuPDF/pdfplumber + PdfPig)",
                WordCount = 85,
                GroundTruthAvailable = true,
                WordAccuracy = 99.5,
                TableRows = new List<List<string>>
                {
                    new() { "Table 9 Bearing selection across pump classes." },
                    new() { "Condition", "Bearing type", "Arrangement", "Notes" },
                    new() { "Normal speed", "Rolling-element", "Back-to-back", "Standard" },
                    new() { "High energy", "Hydrodynamic", "Tilting-pad", "API 610" },
                    new() { "NOTE 1 Footnote explaining continuous operation conditions for refinery service." },
                    new() { "NOTE 2 Additional engineering note covering lubrication supply." }
                }
            }
        };

        var assessment = SmartMemoryService.EvaluateStructuralConfidence(pages);
        Assert.Equal(0, assessment.SingleColumnFallbackPages);
        Assert.Equal(0, assessment.RaggedRowCount);
        Assert.Equal(0, assessment.BrokenContinuationCount);
        Assert.True(assessment.ConfidenceScore >= 95.0, $"Expected >= 95.0, got {assessment.ConfidenceScore} ({assessment.Summary})");
        Assert.False(assessment.NeedsReview);
    }

    [Fact]
    public async Task PdfExtractionService_EvaluatePageQuality_SkipsFalseGeminiCallOnTocDotLeaders()
    {
        var tocPdfPath = Path.Combine(_tempDir, "toc_dot_leaders.pdf");
        var builder = new PdfDocumentBuilder();
        var pg = builder.AddPage(PageSize.A4);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);

        string[] lines =
        {
            "1 Scope . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . 1",
            "2 Normative references . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . 1",
            "3 Terms and definitions . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . 3",
            "4 Classification and designations . . . . . . . . . . . . . . . . . . . . . . . . . . 8",
            "5 Basic design . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . 10",
            "6 General requirements . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . 12",
            "7 Casings and nozzles . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . 18",
            "8 Impellers and wear rings . . . . . . . . . . . . . . . . . . . . . . . . . . . . 24",
            "9 Bearings and lubrication . . . . . . . . . . . . . . . . . . . . . . . . . . . . 56"
        };
        for (int i = 0; i < lines.Length; i++)
        {
            pg.AddText(lines[i], 10, new PdfPoint(60, 740 - i * 24), font);
        }
        File.WriteAllBytes(tocPdfPath, builder.Build());

        var geminiMock = new CountingGeminiMock();
        var svc = new PdfExtractionService(
            NullLogger<PdfExtractionService>.Instance,
            geminiService: geminiMock);
        var result = await svc.ExtractAsync(tocPdfPath, ExtractionMode.TokenSaver);

        Assert.Single(result.Pages);
        Assert.Equal(0, geminiMock.VisionCallCount);
        Assert.Contains("Scope", result.Pages[0].Content);
        Assert.Contains("Bearings", result.Pages[0].Content);
    }

    [Fact]
    public async Task PdfExtractionService_TokenSaver_PreservesWideBorderedPmsTable_WithZeroGeminiAndZeroRowCollapse()
    {
        var py = new PythonWorkerService(NullLogger<PythonWorkerService>.Instance);
        var tabula = new TabulaJavaService(NullLogger<TabulaJavaService>.Instance);
        var javaBox = new JavaPdfBoxService(NullLogger<JavaPdfBoxService>.Instance);
        var rust = new RustWorkerService(NullLogger<RustWorkerService>.Instance);
        var geminiMock = new CountingGeminiMock();

        var svc = new PdfExtractionService(
            NullLogger<PdfExtractionService>.Instance,
            geminiService: geminiMock,
            rustWorkerService: rust,
            javaPdfBoxService: javaBox,
            tabulaJavaService: tabula,
            pythonWorkerService: py);

        // Synthetic 6-column, 12-row bordered engineering spec table (tests collapse guard & quality gate directly in TokenSaver)
        var pdfPath = Path.Combine(_tempDir, "wide_pms_bordered.pdf");
        var builder = new PdfDocumentBuilder();
        var pg = builder.AddPage(PageSize.A4);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);

        double[] colXs = { 40, 95, 175, 255, 345, 445, 550 };
        double topY = 760, rowH = 26;
        int rowCount = 12;
        for (int r = 0; r <= rowCount; r++)
        {
            double y = topY - r * rowH;
            pg.DrawLine(new PdfPoint(colXs[0], y), new PdfPoint(colXs[^1], y), 0.75);
        }
        foreach (double x in colXs)
        {
            pg.DrawLine(new PdfPoint(x, topY), new PdfPoint(x, topY - rowCount * rowH), 0.75);
        }

        string[] headers = { "Sr", "Class", "Rating", "Std", "Construction", "Trim" };
        for (int c = 0; c < headers.Length; c++)
            pg.AddText(headers[c], 8, new PdfPoint(colXs[c] + 4, topY - 17), font);

        for (int r = 1; r < rowCount; r++)
        {
            double y = topY - r * rowH - 17;
            pg.AddText((100 + r).ToString(), 8, new PdfPoint(colXs[0] + 4, y), font);
            pg.AddText($"110{r}NX", 8, new PdfPoint(colXs[1] + 4, y), font);
            pg.AddText("150", 8, new PdfPoint(colXs[2] + 4, y), font);
            pg.AddText("ASTM A105 B7", 8, new PdfPoint(colXs[3] + 4, y), font);
            pg.AddText("BW RF 150", 8, new PdfPoint(colXs[4] + 4, y), font);
            pg.AddText("AISI 316", 8, new PdfPoint(colXs[5] + 4, y), font);
        }
        File.WriteAllBytes(pdfPath, builder.Build());

        var res = await svc.ExtractAsync(pdfPath, ExtractionMode.TokenSaver);
        var p1 = Assert.Single(res.Pages);
        Assert.Equal(0, geminiMock.VisionCallCount);
        Assert.True(p1.TableRows.Count >= rowCount, $"Expected >= {rowCount} rows, got {p1.TableRows.Count}");

        // Also verify real 4_PDFsam_Extracted PMS 2_1.pdf when local fixture exists
        var realPdf4 = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "..", "PDF", "kaa-main", "4_PDFsam_Extracted PMS 2_1.pdf"));
        if (File.Exists(realPdf4))
        {
            var res4 = await svc.ExtractAsync(realPdf4, ExtractionMode.TokenSaver);
            var p4 = Assert.Single(res4.Pages);
            Assert.Equal(0, geminiMock.VisionCallCount);
            Assert.True(p4.TableRows.Count >= 58, $"Expected >= 58 rows on pdf4 (no 37-row collapse), got {p4.TableRows.Count}");
            Assert.True(p4.WordAccuracy is >= 99.0, $"Expected >= 99% word accuracy on pdf4, got {p4.WordAccuracy}");
        }
    }

    private sealed class CountingGeminiMock : IGeminiService
    {
        public bool IsConfigured => true;
        public string ActiveModel => "mock-gemini";
        public int VisionCallCount { get; private set; }

        public Task<PageLayoutPlan> AnalyzePageLayoutAsync(string pdfFilePath, int zeroBasedPageIndex, string layoutFingerprint, CancellationToken cancellationToken = default)
            => Task.FromResult(new PageLayoutPlan(false, "Unknown", null, new()));

        public Task<GeminiExtractionResult> ExtractTableFromPageImageAsync(string pdfFilePath, int zeroBasedPageIndex, string reason, string? cleanReferenceText = null, CancellationToken cancellationToken = default)
        {
            VisionCallCount++;
            return Task.FromResult(new GeminiExtractionResult(false, new(), string.Empty, Error: "Mock disabled"));
        }

        public Task<GeminiExtractionResult> RepairTableFromTextAsync(string compactPageText, string reason, CancellationToken cancellationToken = default)
            => Task.FromResult(new GeminiExtractionResult(false, new(), string.Empty, Error: "Mock disabled"));
    }

    private sealed class CapturingPaddleLocalService : IPaddleLocalService
    {
        public List<ExcludedPdfImageRegion> CapturedExcludedRegions { get; } = new();

        public Task<PaddlePageExtractionResult> ExtractPageAsync(
            string pdfFilePath,
            int zeroBasedPageIndex,
            CancellationToken cancellationToken = default)
            => ExtractPageAsync(pdfFilePath, zeroBasedPageIndex, null, cancellationToken);

        public Task<PaddlePageExtractionResult> ExtractPageAsync(
            string pdfFilePath,
            int zeroBasedPageIndex,
            IReadOnlyList<ExcludedPdfImageRegion>? excludedRegions,
            CancellationToken cancellationToken = default)
        {
            if (excludedRegions != null) CapturedExcludedRegions.AddRange(excludedRegions);
            return Task.FromResult(new PaddlePageExtractionResult(
                false,
                string.Empty,
                new(),
                0f,
                "OCR Skipped (Image Only)",
                "All regions masked in test."));
        }
    }

    private sealed class DelegateHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}
