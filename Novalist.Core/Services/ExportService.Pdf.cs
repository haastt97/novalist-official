using Novalist.Core.Models;

namespace Novalist.Core.Services;

public partial class ExportService
{
    /// <summary>
    /// Lays the book out as a PDF.
    ///
    /// Rendered twice when the gutter is sized from the page count: the gutter
    /// changes the measure, the measure changes the page count, and the page
    /// count changes the gutter. One pass to find out how long the book is,
    /// one to set it with the right gutter. The layout is deterministic, so the
    /// second pass is exact rather than an approximation of the first.
    /// </summary>
    private static void ExportToPdf(
        List<ChapterExportContent> chapters,
        ExportOptions options,
        string outputPath)
    {
        var spec = options.ResolvePreset().Print ?? new PrintSpec();

        var first = RenderPdf(chapters, options, spec, pageCountForGutter: 0);
        var settled = first;
        if (spec.GutterFromPageCount
            && spec.EffectiveGutterInches(first.PageCount) != spec.EffectiveGutterInches(0))
        {
            var pageCount = first.PageCount;
            first.Dispose();
            settled = RenderPdf(chapters, options, spec, pageCount);
        }

        settled.Save(outputPath);
        settled.Dispose();
    }

    private static PdfSharp.Pdf.PdfDocument RenderPdf(
        List<ChapterExportContent> chapters,
        ExportOptions options,
        PrintSpec spec,
        int pageCountForGutter)
        => new PdfBookRenderer(options, spec, pageCountForGutter).Render(chapters);

    private sealed class PdfBookRenderer
    {
        private readonly ExportOptions options;
        private readonly PrintSpec spec;
        private readonly int pageCountForGutter;
        private readonly bool smf;
        private readonly PdfSharp.Pdf.PdfDocument doc;
        private readonly double bleed;
        private readonly double pageWidth;
        private readonly double pageHeight;
        private readonly double indent;
        private readonly double chapterTopMargin;
        private readonly double topMargin;
        private readonly double bottomMargin;
        private readonly double headerY;
        private readonly string bodyFontName;
        private readonly double fontSize;
        private readonly double lineSpacing;
        private readonly double paragraphGap;
        private readonly PdfSharp.Drawing.XFont bodyFont;
        private readonly PdfSharp.Drawing.XFont boldFont;
        private readonly PdfSharp.Drawing.XFont italicFont;
        private readonly PdfSharp.Drawing.XFont boldItalicFont;
        private readonly PdfSharp.Drawing.XFont headingFont;
        private readonly PdfSharp.Drawing.XFont subheadingFont;
        private double margin;
        private double rightMargin;
        private double textWidth;
        private int pageNumber;

        public PdfBookRenderer(ExportOptions options, PrintSpec spec, int pageCountForGutter)
        {
            this.options = options;
            this.spec = spec;
            this.pageCountForGutter = pageCountForGutter;
            var preset = options.ResolvePreset();
            smf = preset.ShunnHeader;
            doc = new PdfSharp.Pdf.PdfDocument();
            doc.Info.Title = options.Title;
            if (!string.IsNullOrWhiteSpace(options.Author))
                doc.Info.Author = options.Author;

            // The sheet is the trim plus bleed on every edge; the trim sits inside
            // it, offset by the bleed. A printer cuts the sheet down to the trim,
            // so anything that has to reach the edge is drawn into the bleed and
            // then cut off.
            bleed = PdfSharp.Drawing.XUnit.FromInch(spec.BleedInches).Point;
            pageWidth = PdfSharp.Drawing.XUnit.FromInch(spec.MediaWidthInches).Point;
            pageHeight = PdfSharp.Drawing.XUnit.FromInch(spec.MediaHeightInches).Point;

            // Per page, because inside and outside swap on facing pages. Seeded
            // with page one's values so the first draw before any NewPage - the
            // cover and the title page - has a measure to use.
            margin = PdfSharp.Drawing.XUnit.FromInch(
                spec.LeftMarginInches(1, pageCountForGutter)).Point + bleed;
            rightMargin = PdfSharp.Drawing.XUnit.FromInch(
                spec.RightMarginInches(1, pageCountForGutter)).Point + bleed;
            topMargin = PdfSharp.Drawing.XUnit.FromInch(spec.MarginTopInches).Point + bleed;
            bottomMargin = PdfSharp.Drawing.XUnit.FromInch(spec.MarginBottomInches).Point + bleed;
            textWidth = pageWidth - margin - rightMargin;

            bodyFontName = string.IsNullOrWhiteSpace(preset.BodyFontFamily)
                ? (smf ? "Courier New" : "Times New Roman")
                : preset.BodyFontFamily;
            fontSize = preset.BodyFontSizePt > 0 ? preset.BodyFontSizePt : 12.0;

            var spacingMultiplier = preset.DoubleSpaced
                ? 2.0
                : (preset.LineSpacingMultiplier > 0 ? preset.LineSpacingMultiplier : 1.5);
            lineSpacing = preset.LineHeightPt > 0 ? preset.LineHeightPt : fontSize * spacingMultiplier;
            paragraphGap = smf ? 0.0 : fontSize * 0.8;
            indent = PdfSharp.Drawing.XUnit.FromInch(preset.FirstLineIndentInches).Point;
            chapterTopMargin = PdfSharp.Drawing.XUnit.FromInch(preset.ChapterTopMarginInches).Point;

            bodyFont = new PdfSharp.Drawing.XFont(bodyFontName, fontSize);
            boldFont = new PdfSharp.Drawing.XFont(bodyFontName, fontSize, PdfSharp.Drawing.XFontStyleEx.Bold);
            italicFont = new PdfSharp.Drawing.XFont(bodyFontName, fontSize, PdfSharp.Drawing.XFontStyleEx.Italic);
            boldItalicFont = new PdfSharp.Drawing.XFont(bodyFontName, fontSize, PdfSharp.Drawing.XFontStyleEx.BoldItalic);
            headingFont = new PdfSharp.Drawing.XFont(bodyFontName, fontSize * 1.35, PdfSharp.Drawing.XFontStyleEx.Bold);
            subheadingFont = new PdfSharp.Drawing.XFont(bodyFontName, fontSize * 1.15, PdfSharp.Drawing.XFontStyleEx.Bold);

            headerY = (topMargin + bleed) / 2;
        }

        public PdfSharp.Pdf.PdfDocument Render(List<ChapterExportContent> chapters)
        {
            if (CoverMediaType(options.CoverImagePath) != null)
                DrawPdfCoverPage(doc, options.CoverImagePath, pageWidth, pageHeight, ref pageNumber, spec);
            DrawTitlePage();
            foreach (var matter in options.Matter.Where(m => m.Placement == "Front"))
                DrawMatter(matter);
            foreach (var chapter in chapters) DrawChapter(chapter);
            foreach (var matter in options.Matter.Where(m => m.Placement == "Back"))
                DrawMatter(matter);
            return doc;
        }

        private PdfSharp.Drawing.XGraphics NewPage(out double y)
        {
            var page = doc.AddPage();
            page.Width = PdfSharp.Drawing.XUnit.FromPoint(pageWidth);
            page.Height = PdfSharp.Drawing.XUnit.FromPoint(pageHeight);
            pageNumber++;

            // Which side of the binding this page falls on decides where the
            // wide margin goes, so the measure is recomputed rather than fixed.
            margin = PdfSharp.Drawing.XUnit.FromInch(
                spec.LeftMarginInches(pageNumber, pageCountForGutter)).Point + bleed;
            rightMargin = PdfSharp.Drawing.XUnit.FromInch(
                spec.RightMarginInches(pageNumber, pageCountForGutter)).Point + bleed;
            textWidth = pageWidth - margin - rightMargin;

            MarkPageBoxes(page, spec);
            var gfx = PdfSharp.Drawing.XGraphics.FromPdfPage(page);

            if (smf && pageNumber > 1)
            {
                var headerText = $"{RunningHead(options)} / {pageNumber}";
                var hw = gfx.MeasureString(headerText, new PdfSharp.Drawing.XFont(bodyFontName, 10));
                gfx.DrawString(headerText,
                    new PdfSharp.Drawing.XFont(bodyFontName, 10),
                    PdfSharp.Drawing.XBrushes.Black,
                    new PdfSharp.Drawing.XPoint(pageWidth - rightMargin - hw.Width, headerY));
            }

            y = topMargin + lineSpacing;
            return gfx;
        }

        private void DrawTitlePage()
        {
            if (options.IncludeTitlePage)
            {
                var tp = doc.AddPage();
                tp.Width = PdfSharp.Drawing.XUnit.FromPoint(pageWidth);
                tp.Height = PdfSharp.Drawing.XUnit.FromPoint(pageHeight);
                MarkPageBoxes(tp, spec);
                pageNumber++;
                using var gfx = PdfSharp.Drawing.XGraphics.FromPdfPage(tp);

                if (smf)
                {
                    if (!string.IsNullOrWhiteSpace(options.Author))
                    {
                        gfx.DrawString(options.Author, bodyFont, PdfSharp.Drawing.XBrushes.Black,
                            new PdfSharp.Drawing.XPoint(margin, margin));
                    }

                    var centerY = pageHeight / 2;
                    var titleUpper = options.Title.ToUpperInvariant();
                    var titleW = gfx.MeasureString(titleUpper, bodyFont);
                    gfx.DrawString(titleUpper, bodyFont, PdfSharp.Drawing.XBrushes.Black,
                        new PdfSharp.Drawing.XPoint((pageWidth - titleW.Width) / 2, centerY - lineSpacing));

                    if (!string.IsNullOrWhiteSpace(options.Author))
                    {
                        var byLine = $"by {options.Author}";
                        var byW = gfx.MeasureString(byLine, bodyFont);
                        gfx.DrawString(byLine, bodyFont, PdfSharp.Drawing.XBrushes.Black,
                            new PdfSharp.Drawing.XPoint((pageWidth - byW.Width) / 2, centerY + lineSpacing));
                    }
                }
                else
                {
                    var titleFont = new PdfSharp.Drawing.XFont(bodyFontName, 24, PdfSharp.Drawing.XFontStyleEx.Bold);
                    var titleW = gfx.MeasureString(options.Title, titleFont);
                    var titleY = pageHeight * 0.4;
                    gfx.DrawString(options.Title, titleFont, PdfSharp.Drawing.XBrushes.Black,
                        new PdfSharp.Drawing.XPoint((pageWidth - titleW.Width) / 2, titleY));

                    if (!string.IsNullOrWhiteSpace(options.Author))
                    {
                        var authorFont = new PdfSharp.Drawing.XFont(bodyFontName, 16, PdfSharp.Drawing.XFontStyleEx.Italic);
                        var authorW = gfx.MeasureString(options.Author, authorFont);
                        gfx.DrawString(options.Author, authorFont, PdfSharp.Drawing.XBrushes.Black,
                            new PdfSharp.Drawing.XPoint((pageWidth - authorW.Width) / 2, titleY + 36));
                    }
                }
            }
        }

        private void DrawMatter(MatterExportContent matter)
        {
            var gfx = NewPage(out var y);
            y = topMargin + chapterTopMargin;
            var matterNotes = new List<string>();
            if (!string.IsNullOrEmpty(matter.Title))
            {
                var titleFont = smf ? bodyFont : headingFont;
                var titleW = gfx.MeasureString(matter.Title, titleFont);
                gfx.DrawString(matter.Title, titleFont, PdfSharp.Drawing.XBrushes.Black,
                    new PdfSharp.Drawing.XPoint((pageWidth - titleW.Width) / 2, y));
                y += lineSpacing * 2;
            }
            var listOrdinal = 0;
            foreach (var block in ParseHtmlToBlocks(matter.HtmlContent).Where(b => b.ImagePath == null))
            {
                listOrdinal = block.List == ListKind.Number ? listOrdinal + 1 : 0;
                DrawParagraph(block, matterNotes, true, listOrdinal, ref gfx, ref y);
                if (paragraphGap > 0) y += paragraphGap;
            }
            gfx.Dispose();
        }

        private void DrawChapter(ChapterExportContent chapter)
        {
            var gfx = NewPage(out var y);
            y = topMargin + chapterTopMargin;
            var chapterNotes = new List<string>();

            // Chapter title
            var chTitleSize = smf ? fontSize : 18;
            var chTitleFontActual = smf ? bodyFont : new PdfSharp.Drawing.XFont(bodyFontName, chTitleSize, PdfSharp.Drawing.XFontStyleEx.Bold);
            var pdfHeading = chapter.Heading;
            var chTitleText = smf ? pdfHeading.ToUpperInvariant() : pdfHeading;
            if (!chapter.HideHeading)
            {
                var ctW = gfx.MeasureString(chTitleText, chTitleFontActual);
                gfx.DrawString(chTitleText, chTitleFontActual, PdfSharp.Drawing.XBrushes.Black,
                    new PdfSharp.Drawing.XPoint((pageWidth - ctW.Width) / 2, y));
                y += lineSpacing * 2;

                if (!string.IsNullOrWhiteSpace(chapter.Subtitle))
                {
                    var subW = gfx.MeasureString(chapter.Subtitle, bodyFont);
                    gfx.DrawString(chapter.Subtitle, bodyFont, PdfSharp.Drawing.XBrushes.Black,
                        new PdfSharp.Drawing.XPoint((pageWidth - subW.Width) / 2, y));
                    y += lineSpacing * 2;
                }
            }
            for (var si = 0; si < chapter.Scenes.Count; si++)
                DrawScene(chapter.Scenes[si], si, chapterNotes, ref gfx, ref y);
            DrawNotes(chapterNotes, ref gfx, ref y);
            gfx.Dispose();
        }

        private void DrawScene(SceneExportContent scene, int si, List<string> chapterNotes,
            ref PdfSharp.Drawing.XGraphics gfx, ref double y)
        {
            // Scene break
            if (si > 0)
            {
                y += lineSpacing;
                if (y > pageHeight - bottomMargin - lineSpacing)
                {
                    gfx.Dispose();
                    gfx = NewPage(out y);
                }

                var separator = EffectiveSeparator(options);
                var sbW = gfx.MeasureString(separator, bodyFont);
                gfx.DrawString(separator, bodyFont, PdfSharp.Drawing.XBrushes.Black,
                    new PdfSharp.Drawing.XPoint((pageWidth - sbW.Width) / 2, y));
                y += lineSpacing;
            }

            var sceneBlocks = ParseHtmlToBlocks(scene.HtmlContent, scene.Footnotes);
            var isFirstPara = si == 0;
            var listOrdinal = 0;
            foreach (var block in sceneBlocks)
            {
                if (block.ImagePath != null)
                {
                    listOrdinal = 0;
                    if (DrawImage(block.ImagePath, ref gfx, ref y)) isFirstPara = false;
                    continue;
                }
                listOrdinal = block.List == ListKind.Number ? listOrdinal + 1 : 0;
                DrawParagraph(block, chapterNotes, isFirstPara, listOrdinal, ref gfx, ref y);
                isFirstPara = false;
                if (paragraphGap > 0) y += paragraphGap;
            }
        }

        private bool DrawImage(string path, ref PdfSharp.Drawing.XGraphics gfx, ref double y)
        {
            if (!File.Exists(path)) return false;
            PdfImage source;
            try
            {
                source = new PdfImage(path);
            }
            catch (Exception exception)
            {
                // Deliberately broad: the decoders behind this throw
                // their own exception types, and a picture the
                // library will not read must not take the export
                // down with it. The image is left out instead.
                System.Diagnostics.Trace.TraceWarning($"PDF image could not be decoded: {exception.GetType().Name}");
                return false;
            }

            using (source)
            {
                var image = source.Image;
                // Scaled to the measure, never enlarged past its own
                // size: a small image blown up to the text width
                // prints as a blur.
                var scale = Math.Min(1.0, textWidth / image.PixelWidth);
                var width = image.PixelWidth * scale;
                var height = image.PixelHeight * scale;

                if (y + height > pageHeight - bottomMargin)
                {
                    gfx.Dispose();
                    gfx = NewPage(out y);
                }

                gfx.DrawImage(image, margin + (textWidth - width) / 2, y, width, height);
                y += height + lineSpacing;
            }
            return true;
        }

        private PdfSharp.Drawing.XFont FontFor(InlineSegment seg, string? styleId)
        {
            if (styleId == "heading") return headingFont;
            if (styleId == "subheading") return subheadingFont;
            var isItalic = seg.Italic || styleId == "blockquote";
            if (seg.Bold && isItalic) return boldItalicFont;
            if (seg.Bold) return boldFont;
            if (isItalic) return italicFont;
            return bodyFont;
        }

        private void DrawParagraph(ExportBlock block, List<string> chapterNotes, bool isFirstPara,
            int listOrdinal, ref PdfSharp.Drawing.XGraphics gfx, ref double y)
        {
            var styledRuns = new List<PdfStyledRun>();
            if (block.List != ListKind.None)
            {
                var marker = block.List == ListKind.Number ? $"{listOrdinal}. " : "\u2022 ";
                styledRuns.Add(new PdfStyledRun(marker, bodyFont));
            }
            foreach (var seg in block.Segments)
            {
                if (seg.FootnoteText != null)
                {
                    chapterNotes.Add(seg.FootnoteText);
                    styledRuns.Add(new PdfStyledRun($"[{chapterNotes.Count}]", bodyFont));
                    continue;
                }
                styledRuns.Add(new PdfStyledRun(seg.Text, FontFor(seg, block.StyleId), seg.Strike));
            }

            var blockIndent = block.List != ListKind.None || block.StyleId is "blockquote" or "poetry"
                ? Math.Max(indent, PdfSharp.Drawing.XUnit.FromInch(0.25).Point)
                : 0.0;
            var firstLineIndent = block.List == ListKind.None && block.StyleId == null && smf && !isFirstPara
                ? indent
                : blockIndent;

            var lines = WrapStyledLines(
                styledRuns, gfx, textWidth - firstLineIndent, textWidth - blockIndent);

            // Moved whole rather than split badly. One line stranded at
            // the foot of a page, or carried alone onto the next, is the
            // mark of a file nobody laid out.
            if (BreaksBadly(spec, lines.Count, y, lineSpacing, pageHeight - bottomMargin))
            {
                gfx.Dispose();
                gfx = NewPage(out y);
            }

            var lineIndent = firstLineIndent;
            foreach (var line in lines)
            {
                if (y > pageHeight - bottomMargin - lineSpacing)
                {
                    gfx.Dispose();
                    gfx = NewPage(out y);
                }

                var x = margin + lineIndent;
                foreach (var run in line)
                {
                    gfx.DrawString(run.Text, run.Font, PdfSharp.Drawing.XBrushes.Black,
                        new PdfSharp.Drawing.XPoint(x, y));
                    var runWidth = gfx.MeasureString(run.Text, run.Font).Width;
                    if (run.Strike)
                    {
                        var strikeY = y - run.Font.Size * 0.3;
                        gfx.DrawLine(PdfSharp.Drawing.XPens.Black, x, strikeY, x + runWidth, strikeY);
                    }
                    x += runWidth;
                }
                lineIndent = blockIndent;
                y += lineSpacing;
            }
        }

        private void DrawNotes(List<string> chapterNotes, ref PdfSharp.Drawing.XGraphics gfx, ref double y)
        {
            // The notes, under the chapter they belong to. Numbering restarts
            // per chapter, which is what the markers in the prose say.
            if (chapterNotes.Count > 0)
            {
                y += lineSpacing;
                for (var n = 0; n < chapterNotes.Count; n++)
                {
                    foreach (var line in WordWrap(
                        $"[{n + 1}] {chapterNotes[n]}", bodyFont, gfx, textWidth))
                    {
                        if (y > pageHeight - bottomMargin - lineSpacing)
                        {
                            gfx.Dispose();
                            gfx = NewPage(out y);
                        }
                        gfx.DrawString(line, bodyFont, PdfSharp.Drawing.XBrushes.Black,
                            new PdfSharp.Drawing.XPoint(margin, y));
                        y += lineSpacing;
                    }
                }
            }
        }
    }
}
