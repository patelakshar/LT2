using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Graphics.Colors;

namespace PdfSolverMvc.Services;

// Helper facade over PdfPigStrikethroughService and PdfPigGridExtractor.
public static class PdfGridExtractor
{
    public sealed record StrikeSegment(double Left, double Right, double CenterY, double Height, string ColorHex, bool IsAnnotation = false);

    public sealed record LetterBox(
        char Character,
        double Left,
        double Right,
        double Bottom,
        double Top,
        double CenterX,
        double CenterY,
        double Height,
        double Width,
        string ColorHex,
        bool IsStruck,
        StrikeSegment? MatchedStrike = null);

    public sealed record WordBox(
        double Left,
        double Right,
        double Bottom,
        double Top,
        double Height,
        double Width,
        string Text,
        string? ColorHex = null,
        bool IsStruck = false);

    public sealed record VerticalLineSegment(double X, double YBottom, double YTop);

    public static string ColorToHex(IColor? color) =>
        PdfPigStrikethroughService.ColorToHex(color);

    public static List<StrikeSegment> CollectAllStrikeSegments(Page page, List<double>? horizontalBorders = null, double? tableWidth = null)
    {
        var segs = PdfPigStrikethroughService.CollectAllStrikeSegments(page, horizontalBorders, tableWidth);
        return segs.Select(s => new StrikeSegment(s.Left, s.Right, s.CenterY, s.Height, s.ColorHex, s.IsAnnotation)).ToList();
    }

    public static List<LetterBox> CheckGlyphsStrikethrough(
        IReadOnlyList<Letter> letters,
        List<StrikeSegment> strikeSegments,
        List<double>? verticalColumnGrid = null,
        List<double>? horizontalRowGrid = null)
    {
        var sSegs = strikeSegments.Select(s => new PdfPigStrikethroughService.StrikeSegment(s.Left, s.Right, s.CenterY, s.Height, s.ColorHex, s.IsAnnotation)).ToList();
        var glyphs = PdfPigStrikethroughService.CheckGlyphsStrikethrough(letters, sSegs, verticalColumnGrid, horizontalRowGrid);
        return glyphs.Select(g => new LetterBox(
            g.Character, g.Left, g.Right, g.Bottom, g.Top, g.CenterX, g.CenterY, g.Height, g.Width, g.ColorHex, g.IsStruck,
            g.MatchedStrike != null ? new StrikeSegment(g.MatchedStrike.Left, g.MatchedStrike.Right, g.MatchedStrike.CenterY, g.MatchedStrike.Height, g.MatchedStrike.ColorHex, g.MatchedStrike.IsAnnotation) : null)).ToList();
    }

    public static List<WordBox> BuildWordsFromGlyphs(List<LetterBox> glyphs)
    {
        var sGlyphs = glyphs.Select(g => new PdfPigStrikethroughService.LetterBox(
            g.Character, g.Left, g.Right, g.Bottom, g.Top, g.CenterX, g.CenterY, g.Height, g.Width, g.ColorHex, g.IsStruck,
            g.MatchedStrike != null ? new PdfPigStrikethroughService.StrikeSegment(g.MatchedStrike.Left, g.MatchedStrike.Right, g.MatchedStrike.CenterY, g.MatchedStrike.Height, g.MatchedStrike.ColorHex, g.MatchedStrike.IsAnnotation) : null)).ToList();
        var words = PdfPigStrikethroughService.BuildWordsFromGlyphs(sGlyphs);
        return words.Select(w => new WordBox(
            w.Left, w.Right, w.Bottom, w.Top, w.Height, w.Width, w.Text, w.ColorHex, w.IsStruck)).ToList();
    }

    public static string FormatCellWords(List<WordBox> cellWords)
    {
        var sWords = cellWords.Select(w => new PdfPigStrikethroughService.WordBox(
            w.Left, w.Right, w.Bottom, w.Top, w.Height, w.Width, w.Text, w.ColorHex, w.IsStruck)).ToList();
        return PdfPigStrikethroughService.FormatCellWords(sWords);
    }

    public static string MergeAdjacentStruckMarkdown(string text) =>
        PdfPigStrikethroughService.MergeAdjacentStruckMarkdown(text);

    public static string NormalizeCellText(string text) =>
        PdfPigStrikethroughService.NormalizeCellText(text);

    public static bool TryExtractGridTable(
        Page page,
        IReadOnlyList<Letter> letters,
        out string alignedText,
        out List<List<string>> tableRows,
        out string? diagnostics,
        IReadOnlyList<PdfPigStrikethroughService.StrikeSegment>? extraStrikeSegments = null)
    {
        return PdfPigGridExtractor.TryExtractGridTable(page, letters, out alignedText, out tableRows, out diagnostics, extraStrikeSegments);
    }
}
