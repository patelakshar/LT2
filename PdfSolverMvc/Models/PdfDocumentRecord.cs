using System.ComponentModel.DataAnnotations;

namespace PdfSolverMvc.Models;

// Database record for an uploaded PDF and its extracted text/table JSON.
public class PdfDocumentRecord
{
    public int Id { get; set; }

    [Required]
    [MaxLength(260)]
    public string OriginalFileName { get; set; } = string.Empty;

    [Required]
    [MaxLength(260)]
    public string StoredFileName { get; set; } = string.Empty;

    public long FileSizeBytes { get; set; }

    public int PageCount { get; set; }

    /// <summary>
    /// DirectText, PaddleLocal, HybridLocal, HybridAi, AiExtracted, ScannedOnly, or Failed
    /// </summary>
    [MaxLength(50)]
    public string ExtractionMethod { get; set; } = "DirectText";

    /// <summary>
    /// Processed, PartialScanned, or Error
    /// </summary>
    [MaxLength(50)]
    public string Status { get; set; } = "Processed";

    public DateTime UploadedAtUtc { get; set; } = DateTime.UtcNow;

    public string RawExtractedText { get; set; } = string.Empty;

    /// <summary>
    /// JSON array of per-page extracted content objects.
    /// </summary>
    public string PageTextsJson { get; set; } = "[]";

    /// <summary>
    /// Extraction mode: NativeOnly, TokenSaver (default), or FullAi.
    /// </summary>
    public ExtractionMode Mode { get; set; } = ExtractionMode.TokenSaver;

    /// <summary>
    /// Name of the active Gemini model (e.g., "gemini-3.8-flash").
    /// </summary>
    public string? ActiveGeminiModel { get; set; }

    /// <summary>
    /// Actual model used for extraction ("gemini-3.8-flash", "gemini-3.5-flash-lite", or "Local (PdfPig)" when 0 AI calls were made).
    /// </summary>
    [MaxLength(100)]
    public string ModelUsed { get; set; } = "Local (PdfPig)";

    public int InputTokens { get; set; }

    public int OutputTokens { get; set; }

    public int ThinkingTokens { get; set; }

    public int TotalTokens { get; set; }

    public string? CustomPrompt { get; set; }

    public string? AiSolution { get; set; }

    public string? Notes { get; set; }

    /// <summary>
    /// Canonical sheet/document layout fingerprint detected by SmartMemoryService (e.g. API-610-DATASHEET, PIPING-COMPONENTS-MATRIX).
    /// </summary>
    [MaxLength(120)]
    public string? LayoutProfile { get; set; }

    /// <summary>
    /// Structural grid quality score (0-100) combining column regularity, glued-colon absence, false-strike safety, and row integrity.
    /// </summary>
    public double? StructuralConfidence { get; set; }

    /// <summary>
    /// JSON serialized SmartMemoryReport recording applied, skipped, and safety-blocked rules for this extraction.
    /// </summary>
    public string? MemoryAuditJson { get; set; }

    /// <summary>
    /// JSON serialized list of discovered pending correction-rule suggestions awaiting user approval.
    /// </summary>
    public string? PendingSuggestionsJson { get; set; }

    /// <summary>
    /// Human-readable name of the extraction library/engine(s) used (e.g. PdfPig, Sdcb.PaddleOCR, Gemini).
    /// </summary>
    public string GetToolSummary()
    {
        if (ModelUsed.Contains("Template", StringComparison.OrdinalIgnoreCase))
            return ModelUsed;
        if (ExtractionMethod.Equals("MultiToolConsensus", StringComparison.OrdinalIgnoreCase) ||
            ModelUsed.Contains("Poppler", StringComparison.OrdinalIgnoreCase) ||
            ModelUsed.Contains("PDFBox", StringComparison.OrdinalIgnoreCase) ||
            ModelUsed.Contains("Tabula", StringComparison.OrdinalIgnoreCase) ||
            ModelUsed.Contains("Rust", StringComparison.OrdinalIgnoreCase))
            return ModelUsed;
        if (ExtractionMethod.Equals("PaddleLocal", StringComparison.OrdinalIgnoreCase))
            return "Sdcb.PaddleOCR";
        if (ExtractionMethod.Equals("HybridLocal", StringComparison.OrdinalIgnoreCase) ||
            ModelUsed.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase))
            return "PdfPig + Sdcb.PaddleOCR";
        if (ExtractionMethod.Equals("DirectText", StringComparison.OrdinalIgnoreCase))
            return "PdfPig";
        if (ExtractionMethod.Equals("HybridAi", StringComparison.OrdinalIgnoreCase))
            return ModelUsed.StartsWith("Local", StringComparison.OrdinalIgnoreCase)
                ? "PdfPig"
                : $"PdfPig + Gemini ({ModelUsed})";
        if (ExtractionMethod.Equals("ScannedOnly", StringComparison.OrdinalIgnoreCase))
            return "PdfPig (Scanned)";
        if (!string.IsNullOrWhiteSpace(ModelUsed) && !ModelUsed.StartsWith("Local", StringComparison.OrdinalIgnoreCase))
            return $"Gemini ({ModelUsed})";
        return "PdfPig";
    }
}

public class PdfPageContent
{
    public int PageNumber { get; set; }
    public string ExtractionType { get; set; } = "Text";
    public int WordCount { get; set; }
    public string Content { get; set; } = string.Empty;

    /// <summary>
    /// Column-aligned 2D grid of extracted rows and cells (preserving blank cells).
    /// </summary>
    public List<List<string>> TableRows { get; set; } = new();

    /// <summary>
    /// Page rotation in degrees (e.g., 0, 90, 180, 270).
    /// </summary>
    public double? RotationDegrees { get; set; }

    /// <summary>
    /// Per-page extraction diagnostics.
    /// </summary>
    public string? ExtractionNotes { get; set; }

    /// <summary>
    /// Embedded raster images/logos extracted separately from this page.
    /// </summary>
    public List<PdfExtractedImage> Images { get; set; } = new();

    /// <summary>
    /// Character accuracy against selectable source text.
    /// </summary>
    public double? CharacterAccuracy { get; set; }

    /// <summary>
    /// Word accuracy against selectable source text.
    /// </summary>
    public double? WordAccuracy { get; set; }

    public int MissingWordCount { get; set; }
    public int ExtraWordCount { get; set; }

    public bool GroundTruthAvailable { get; set; }
    public string AccuracyStatus { get; set; } = "Visual Review Required";

    /// <summary>
    /// 2D boolean mask indicating which cells (by row/column) have horizontal strikethrough lines.
    /// Serialized as JSON array of arrays: [[bool, bool...], [bool, bool...]...].
    /// </summary>
    public string? StruckCellsMask { get; set; }

    public string GetToolName(string? documentModelUsed = null)
    {
        if (ExtractionType.StartsWith("Template (", StringComparison.OrdinalIgnoreCase))
            return ExtractionType;
        if (ExtractionType.StartsWith("Multi-Tool", StringComparison.OrdinalIgnoreCase) ||
            ExtractionType.StartsWith("Poppler", StringComparison.OrdinalIgnoreCase) ||
            ExtractionType.StartsWith("Java PDFBox", StringComparison.OrdinalIgnoreCase) ||
            ExtractionType.StartsWith("Rust", StringComparison.OrdinalIgnoreCase))
            return ExtractionType;
        if (ExtractionType.Contains("Hybrid", StringComparison.OrdinalIgnoreCase) &&
            ExtractionType.Contains("PaddleOCR", StringComparison.OrdinalIgnoreCase))
            return "PdfPig + Sdcb.PaddleOCR";
        if (ExtractionType.StartsWith("PaddleOCR", StringComparison.OrdinalIgnoreCase))
            return "Sdcb.PaddleOCR";
        if (ExtractionType.StartsWith("AI", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(documentModelUsed) || documentModelUsed.StartsWith("Local", StringComparison.OrdinalIgnoreCase)
                ? "Gemini AI"
                : $"Gemini ({documentModelUsed})";
        if (ExtractionType.StartsWith("Scanned", StringComparison.OrdinalIgnoreCase))
            return "None (Scanned)";
        return "PdfPig";
    }
}

public class PdfExtractedImage
{
    public string ImageId { get; set; } = string.Empty;
    public int PageNumber { get; set; }
    public string RelativeFileName { get; set; } = string.Empty;
    public int WidthPx { get; set; }
    public int HeightPx { get; set; }
    public double BoundsLeft { get; set; }
    public double BoundsBottom { get; set; }
    public double BoundsWidth { get; set; }
    public double BoundsHeight { get; set; }
    public string? NearbyCaption { get; set; }
    public int? TargetRowIndex { get; set; }
    public int? TargetColIndex { get; set; }
    public bool IsMeaningfulPhoto =>
        BoundsWidth >= 16.0 &&
        BoundsHeight >= 12.0 &&
        (BoundsWidth * BoundsHeight) >= 324.0;
}
