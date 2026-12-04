using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

// Wrapper around ExportService for Excel (.xlsx) downloads.
public class ExcelExportService
{
    private readonly ExportService _exportService;

    public ExcelExportService(ExportService? exportService = null)
    {
        _exportService = exportService ?? new ExportService();
    }

    public byte[] ExportToExcel(
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruckCells = false,
        string? imageFolder = null)
    {
        return _exportService.ExportToExcel(document, pages, excludeStruckCells, imageFolder);
    }
}
