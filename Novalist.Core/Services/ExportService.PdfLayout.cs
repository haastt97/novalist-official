using Novalist.Core.Models;

namespace Novalist.Core.Services;

public partial class ExportService
{
    /// <summary>
    /// Marks the trim and bleed boxes on a page.
    ///
    /// The media box is the sheet; the trim box is where the printer cuts. A
    /// file that does not say where the cut goes is the single most common
    /// reason a print job comes back, because the printer has to guess and a
    /// guess an eighth of an inch out is a white sliver down one edge.
    ///
    /// Nothing is written when there is no bleed: with the two boxes equal the
    /// entries carry no information a reader does not already have.
    /// </summary>
    private static void MarkPageBoxes(PdfSharp.Pdf.PdfPage page, PrintSpec spec)
    {
        if (spec.BleedInches <= 0) return;

        var bleed = PdfSharp.Drawing.XUnit.FromInch(spec.BleedInches).Point;
        var trimWidth = PdfSharp.Drawing.XUnit.FromInch(spec.TrimWidthInches).Point;
        var trimHeight = PdfSharp.Drawing.XUnit.FromInch(spec.TrimHeightInches).Point;

        page.TrimBox = new PdfSharp.Pdf.PdfRectangle(
            new PdfSharp.Drawing.XRect(bleed, bleed, trimWidth, trimHeight));
        page.BleedBox = new PdfSharp.Pdf.PdfRectangle(
            new PdfSharp.Drawing.XRect(
                0, 0, trimWidth + bleed * 2, trimHeight + bleed * 2));
    }

    /// <summary>
    /// Whether a paragraph should start on the next page rather than here.
    ///
    /// A paragraph that leaves one line at the foot of a page (an orphan) or
    /// carries one line onto the next (a widow) is the mark of a file nobody
    /// laid out. Moving the whole paragraph is the cheap fix and the one a
    /// typesetter would make.
    /// </summary>
    internal static bool BreaksBadly(
        PrintSpec spec, int lineCount, double y, double lineSpacing, double pageBottom)
    {
        if (!spec.AvoidWidowsAndOrphans || spec.MinLinesTogether < 2) return false;

        var fits = (int)Math.Floor((pageBottom - y) / Math.Max(1.0, lineSpacing));
        if (fits <= 0) return false;

        // A paragraph shorter than the rule cannot be split badly - wherever it
        // lands, it lands whole.
        if (lineCount <= spec.MinLinesTogether) return false;

        // Nor can one that fits where it is: there is no second page to strand
        // anything on.
        if (lineCount <= fits) return false;

        // Too few lines left here, or too few carried over.
        return fits < spec.MinLinesTogether || lineCount - fits < spec.MinLinesTogether;
    }

    /// <summary>
    /// Wraps text to the width, starting a new line at every newline in it - a
    /// line break the writer typed - and keeping an empty line between two
    /// breaks in a row.
    /// </summary>
    private static List<string> WordWrap(
    string text,
    PdfSharp.Drawing.XFont font,
    PdfSharp.Drawing.XGraphics gfx,
    double maxWidth)
    {
        var pieces = text.Split('\n');
        if (pieces.Length == 1) return WrapLine(text, font, gfx, maxWidth);

        var lines = new List<string>();
        foreach (var piece in pieces)
        {
            var wrapped = WrapLine(piece, font, gfx, maxWidth);
            lines.AddRange(wrapped.Count > 0 ? wrapped : [string.Empty]);
        }
        return lines;
    }

    /// <summary>One styled run on a wrapped PDF line.</summary>
    internal sealed record PdfStyledRun(
        string Text, PdfSharp.Drawing.XFont Font, bool Strike = false);

    private static bool IsCjkBreakable(char c) =>
        c is (>= '\u3040' and <= '\u30FF')
            or (>= '\u3400' and <= '\u4DBF')
            or (>= '\u4E00' and <= '\u9FFF')
            or (>= '\uAC00' and <= '\uD7AF')
            or (>= '\u3000' and <= '\u303F')
            or (>= '\uFF00' and <= '\uFFEF');

    private static IEnumerable<(string Text, bool IsSpace)> TokenizeForWrap(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == ' ')
            {
                while (i < text.Length && text[i] == ' ') i++;
                yield return (" ", true);
            }
            else if (IsCjkBreakable(text[i]))
            {
                yield return (text[i].ToString(), false);
                i++;
            }
            else
            {
                var start = i;
                while (i < text.Length && text[i] != ' ' && !IsCjkBreakable(text[i])) i++;
                yield return (text[start..i], false);
            }
        }
    }

    /// <summary>
    /// Wraps styled runs across lines, supporting hard line breaks, CJK
    /// character wrapping, and long tokens without ASCII spaces.
    /// </summary>
    internal static List<List<PdfStyledRun>> WrapStyledLines(
        IReadOnlyList<PdfStyledRun> runs,
        PdfSharp.Drawing.XGraphics gfx,
        double firstLineWidth,
        double continuationWidth)
    {
        // Split into hard lines on explicit newlines first.
        var hardLines = new List<List<PdfStyledRun>> { new() };
        foreach (var run in runs)
        {
            var parts = run.Text.Split('\n');
            for (var p = 0; p < parts.Length; p++)
            {
                if (p > 0) hardLines.Add([]);
                if (parts[p].Length > 0)
                    hardLines[^1].Add(new PdfStyledRun(parts[p], run.Font, run.Strike));
            }
        }

        var result = new List<List<PdfStyledRun>>();
        foreach (var hardLine in hardLines)
        {
            var wrapped = WrapSingleStyledLine(
                hardLine, gfx,
                result.Count == 0 ? firstLineWidth : continuationWidth,
                continuationWidth);
            if (wrapped.Count > 0)
                result.AddRange(wrapped);
            else if (hardLines.Count > 1)
                result.Add([]);
        }
        return result;
    }

    private static List<List<PdfStyledRun>> WrapSingleStyledLine(
        List<PdfStyledRun> runs,
        PdfSharp.Drawing.XGraphics gfx,
        double firstLineWidth,
        double continuationWidth)
    {
        var lines = new List<List<PdfStyledRun>>();
        var line = new List<PdfStyledRun>();
        var lineWidth = 0.0;
        PdfSharp.Drawing.XFont? pendingSpaceFont = null;
        var pendingSpaceWidth = 0.0;

        double Limit() => lines.Count == 0 ? firstLineWidth : continuationWidth;

        void Flush()
        {
            lines.Add(line);
            line = [];
            lineWidth = 0;
            pendingSpaceFont = null;
            pendingSpaceWidth = 0;
        }

        void AppendRun(string text, PdfSharp.Drawing.XFont font, bool strike, double width)
        {
            if (line.Count > 0 && ReferenceEquals(line[^1].Font, font) && line[^1].Strike == strike)
                line[^1] = new PdfStyledRun(line[^1].Text + text, font, strike);
            else
                line.Add(new PdfStyledRun(text, font, strike));
            lineWidth += width;
        }

        foreach (var run in runs)
        {
            foreach (var (token, isSpace) in TokenizeForWrap(run.Text))
            {
                if (isSpace)
                {
                    if (line.Count > 0)
                    {
                        pendingSpaceFont = run.Font;
                        pendingSpaceWidth = gfx.MeasureString(" ", run.Font).Width;
                    }
                    continue;
                }

                var tokenWidth = gfx.MeasureString(token, run.Font).Width;
                var spaceWidth = pendingSpaceFont != null ? pendingSpaceWidth : 0.0;
                if (line.Count > 0 && lineWidth + spaceWidth + tokenWidth > Limit())
                    Flush();

                if (tokenWidth > Limit() && token.Length > 1)
                {
                    var offset = 0;
                    while (offset < token.Length)
                    {
                        var available = Limit() - lineWidth;
                        var take = 1;
                        while (offset + take < token.Length
                            && gfx.MeasureString(token.Substring(offset, take + 1), run.Font).Width <= available)
                            take++;
                        var chunk = token.Substring(offset, take);
                        AppendRun(chunk, run.Font, run.Strike, gfx.MeasureString(chunk, run.Font).Width);
                        offset += take;
                        if (offset < token.Length)
                            Flush();
                    }
                    continue;
                }

                if (pendingSpaceFont != null && line.Count > 0)
                {
                    AppendRun(" ", pendingSpaceFont, false, pendingSpaceWidth);
                    pendingSpaceFont = null;
                    pendingSpaceWidth = 0;
                }
                AppendRun(token, run.Font, run.Strike, tokenWidth);
            }
        }

        if (line.Count > 0)
            lines.Add(line);
        return lines;
    }

    internal static List<string> WrapLine(
        string text,
        PdfSharp.Drawing.XFont font,
        PdfSharp.Drawing.XGraphics gfx,
        double maxWidth)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var styled = WrapSingleStyledLine([new PdfStyledRun(text, font)], gfx, maxWidth, maxWidth);
        return [.. styled.Select(line => string.Concat(line.Select(r => r.Text)))];
    }

    /// <summary>
    /// Adds a full-page cover, scaled to fit and centred so the image is never
    /// distorted. Any failure to decode the image is swallowed: an export that
    /// produces the book without a cover beats one that produces nothing.
    /// </summary>
    private static void DrawPdfCoverPage(
        PdfSharp.Pdf.PdfDocument doc,
        string coverPath,
        double pageWidth,
        double pageHeight,
        ref int pageNumber,
        PrintSpec spec)
    {
        PdfImage source;
        try
        {
            source = new PdfImage(coverPath);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning($"PDF cover could not be decoded: {exception.GetType().Name}");
            return;
        }

        using (source)
        {
            var image = source.Image;
            var page = doc.AddPage();
            page.Width = PdfSharp.Drawing.XUnit.FromPoint(pageWidth);
            page.Height = PdfSharp.Drawing.XUnit.FromPoint(pageHeight);
            MarkPageBoxes(page, spec);
            pageNumber++;

            using var gfx = PdfSharp.Drawing.XGraphics.FromPdfPage(page);
            var scale = Math.Min(pageWidth / image.PixelWidth, pageHeight / image.PixelHeight);
            var drawWidth = image.PixelWidth * scale;
            var drawHeight = image.PixelHeight * scale;
            gfx.DrawImage(
                image,
                (pageWidth - drawWidth) / 2,
                (pageHeight - drawHeight) / 2,
                drawWidth,
                drawHeight);
        }
    }
}
