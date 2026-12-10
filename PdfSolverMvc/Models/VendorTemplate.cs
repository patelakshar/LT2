using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace PdfSolverMvc.Models;

public sealed class TemplateZoneRule
{
    public string Name { get; set; } = "Table Zone";
    public double LeftPct { get; set; } = 0;
    public double TopPct { get; set; } = 0;
    public double RightPct { get; set; } = 100;
    public double BottomPct { get; set; } = 100;
    public string? ColumnBoundaryPcts { get; set; }
    public double RowTolerancePt { get; set; } = 5.0;
    public string PreferredTool { get; set; } = "Auto";
}

public class VendorTemplate
{
    public int Id { get; set; }

    [Required]
    [MaxLength(160)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(500)]
    public string? MatchKeyword { get; set; }

    public int? PageFilter { get; set; }

    [Required]
    public string ZonesJson { get; set; } = "[]";

    public bool Enabled { get; set; } = true;

    public int HitCount { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public List<TemplateZoneRule> GetZones()
    {
        if (string.IsNullOrWhiteSpace(ZonesJson)) return new List<TemplateZoneRule>();
        try
        {
            return JsonSerializer.Deserialize<List<TemplateZoneRule>>(ZonesJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }) ?? new List<TemplateZoneRule>();
        }
        catch
        {
            return new List<TemplateZoneRule>();
        }
    }

    public static List<double> ParseBoundaryPercentages(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return new List<double>();
        return csv.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => double.TryParse(s.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : -1)
            .Where(v => v > 0.0 && v < 100.0)
            .Distinct()
            .OrderBy(v => v)
            .ToList();
    }
}
