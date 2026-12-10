using System.ComponentModel.DataAnnotations;

namespace PdfSolverMvc.Models;

public enum ToolRuleCondition
{
    AnyPage = 0,
    DigitalTablePage = 1,
    LowAccuracyBelow95 = 2,
    ScannedOrCadPage = 3,
    HasEmbeddedImages = 4,
    LowAccuracyBelow100 = 5
}

public enum ToolRuleStrategy
{
    ConsensusBest = 0,
    PreferPdfPig = 1,
    PreferPoppler = 2,
    PreferJavaPdfBox = 3,
    PreferRustPdfOxide = 4,
    PreferPaddleOcr = 5,
    CombineVectorAndOcr = 6
}

public class ToolRoutingRule
{
    public int Id { get; set; }

    [Required]
    [MaxLength(160)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(60)]
    public string? PageFilter { get; set; }

    [MaxLength(300)]
    public string? MatchKeyword { get; set; }

    public ToolRuleCondition Condition { get; set; } = ToolRuleCondition.AnyPage;

    public ToolRuleStrategy Strategy { get; set; } = ToolRuleStrategy.ConsensusBest;

    public bool MaskExtractedImagesFromOcr { get; set; } = true;

    public bool PreserveStrikethrough { get; set; } = true;

    public int Priority { get; set; } = 100;

    public bool Enabled { get; set; } = true;

    public int HitCount { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
