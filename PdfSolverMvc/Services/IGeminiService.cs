using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

public record ProposedCorrectionRule(
    string RuleType,
    string? ColumnFilter,
    string FindText,
    string? ReplaceWith,
    string? Reason = null);

public record ProposedVendorTemplate(
    string Name,
    string? MatchKeyword,
    List<TemplateZoneRule> Zones);

public record RuleProposalResult(
    bool Success,
    List<ProposedCorrectionRule> CorrectionRules,
    ProposedVendorTemplate? Template,
    string? Summary = null,
    string? Error = null,
    GeminiTokenUsage? Usage = null);

public record GeminiTokenUsage(
    string ModelUsed,
    int InputTokens,
    int OutputTokens,
    int ThinkingTokens,
    int TotalTokens);

public record GeminiExtractionResult(
    bool Success,
    List<List<string>> TableRows,
    string Content,
    string? Summary = null,
    string? Error = null,
    GeminiTokenUsage? Usage = null);

public record LayoutZonePlan(
    string Name,
    string Tool,
    double XLeftPct,
    double XRightPct,
    double YTopPct,
    double YBottomPct);

public record PageLayoutPlan(
    bool Success,
    string PageType,
    double? SplitXPct,
    List<LayoutZonePlan> Zones,
    string? Notes = null,
    bool FromCache = false,
    GeminiTokenUsage? Usage = null);

public interface IGeminiService
{
    bool IsConfigured { get; }
    int ConfiguredKeyCount => IsConfigured ? 1 : 0;
    string ActiveModel { get; }
    IReadOnlyList<string> ModelChain => new[] { ActiveModel };

    Task<PageLayoutPlan> AnalyzePageLayoutAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        string layoutFingerprint,
        CancellationToken cancellationToken = default);

    Task<GeminiExtractionResult> ExtractTableFromPageImageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        string reason,
        string? cleanReferenceText = null,
        CancellationToken cancellationToken = default);

    Task<GeminiExtractionResult> RepairTableFromTextAsync(
        string compactPageText,
        string reason,
        CancellationToken cancellationToken = default);

    Task<RuleProposalResult> ProposeRulesFromPageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        string tablePreview,
        IReadOnlyList<string> missingTokens,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new RuleProposalResult(false, new(), null, Error: "Not supported by this provider."));
}
