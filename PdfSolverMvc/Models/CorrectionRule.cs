using System.ComponentModel.DataAnnotations;

namespace PdfSolverMvc.Models;

public enum CorrectionRuleType
{
    ReplaceText = 0,
    RenameHeader = 1,
    ForcePlain = 2,
    ForceStrike = 3,
    DeletedRowKeyword = 4,
    ForcePlainRow = 5,
    SplitCellIntoRight = 6,
    ShiftCellColumns = 7,
    MergeBrokenRows = 8
}

public class CorrectionRule
{
    public int Id { get; set; }

    public CorrectionRuleType RuleType { get; set; } = CorrectionRuleType.ReplaceText;

    [MaxLength(200)]
    public string? ColumnFilter { get; set; }

    [Required]
    [MaxLength(500)]
    public string FindText { get; set; } = string.Empty;

    [MaxLength(500)]
    public string? ReplaceWith { get; set; }

    [MaxLength(80)]
    public string? PageFilter { get; set; }

    [MaxLength(200)]
    public string? MatchKeyword { get; set; }

    [MaxLength(300)]
    public string? Notes { get; set; }

    public bool Enabled { get; set; } = true;

    public int HitCount { get; set; }

    public int LastRunHitCount { get; set; }

    public int RejectedCount { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
