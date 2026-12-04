using System.ComponentModel.DataAnnotations;

namespace PdfSolverMvc.Models;

public enum CorrectionRuleType
{
    ReplaceText = 0,
    RenameHeader = 1,
    ForcePlain = 2,
    ForceStrike = 3,
    DeletedRowKeyword = 4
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

    public bool Enabled { get; set; } = true;

    public int HitCount { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
