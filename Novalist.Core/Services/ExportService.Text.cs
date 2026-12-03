using System.Text;
using static Novalist.Core.Services.ExportProse;

namespace Novalist.Core.Services;

public partial class ExportService
{
    // ─── Final Draft (.fdx) ──────────────────────────────────────────

    private async Task ExportToFinalDraftAsync(List<ChapterExportContent> chapters, ExportOptions options, string outputPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"no\"?>");
        sb.AppendLine("<FinalDraft DocumentType=\"Script\" Template=\"No\" Version=\"5\">");
        sb.AppendLine("  <Content>");

        if (options.IncludeTitlePage && !string.IsNullOrWhiteSpace(options.Title))
        {
            sb.AppendLine("    <Paragraph Type=\"General\"><Text>" + XmlEscape(options.Title) + "</Text></Paragraph>");
            if (!string.IsNullOrWhiteSpace(options.Author))
                sb.AppendLine("    <Paragraph Type=\"General\"><Text>" + XmlEscape(options.Author) + "</Text></Paragraph>");
        }

        foreach (var chapter in chapters)
        {
            var fdxHeading = chapter.Heading.ToUpperInvariant();
            sb.AppendLine($"    <Paragraph Type=\"Scene Heading\"><Text>{XmlEscape(fdxHeading)}</Text></Paragraph>");
            foreach (var scene in chapter.Scenes)
            {
                sb.AppendLine($"    <Paragraph Type=\"Scene Heading\"><Text>{XmlEscape(scene.Title.ToUpperInvariant())}</Text></Paragraph>");
                foreach (var para in ParseHtmlToParagraphs(scene.HtmlContent))
                {
                    var text = string.Concat(para.Select(p => p.Text));
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    sb.AppendLine($"    <Paragraph Type=\"Action\"><Text>{XmlEscape(text.Trim())}</Text></Paragraph>");
                }
            }
        }

        sb.AppendLine("  </Content>");
        sb.AppendLine("</FinalDraft>");
        await File.WriteAllTextAsync(outputPath, sb.ToString(), Encoding.UTF8);
    }

    private static string XmlEscape(string s)
        => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    // ─── LaTeX ───────────────────────────────────────────────────────

    private async Task ExportToLatexAsync(List<ChapterExportContent> chapters, ExportOptions options, string outputPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("\\documentclass[12pt,a4paper]{book}");
        sb.AppendLine("\\usepackage[utf8]{inputenc}");
        sb.AppendLine("\\usepackage{csquotes}");
        sb.AppendLine("\\usepackage{setspace}");
        // \sout comes from ulem; without it a struck line fails to compile.
        sb.AppendLine("\\usepackage[normalem]{ulem}");
        // Real drop caps, for a layout that asks for one.
        sb.AppendLine("\\usepackage{lettrine}");
        // Images and unnumbered figure captions.
        sb.AppendLine("\\usepackage{graphicx}");
        sb.AppendLine("\\usepackage{caption}");
        sb.AppendLine("\\doublespacing");
        if (!string.IsNullOrWhiteSpace(options.Title)) sb.AppendLine($"\\title{{{LatexEscape(options.Title)}}}");
        if (!string.IsNullOrWhiteSpace(options.Author)) sb.AppendLine($"\\author{{{LatexEscape(options.Author)}}}");
        sb.AppendLine("\\begin{document}");
        if (options.IncludeTitlePage) sb.AppendLine("\\maketitle");

        foreach (var matter in options.Matter.Where(m => m.Placement == "Front"))
            AppendLatexMatter(sb, matter);

        var latexPreset = options.ResolvePreset();
        var separator = LatexEscape(EffectiveSeparator(options));
        foreach (var chapter in chapters)
        {
            // Starred, because the heading already carries whatever numbering
            // the layout asks for and LaTeX's own would print a second one.
            if (!chapter.HideHeading)
            {
                sb.AppendLine($"\\chapter*{{{LatexEscape(chapter.Heading)}}}");
                if (!string.IsNullOrWhiteSpace(chapter.Subtitle))
                    sb.AppendLine(
                        $"\\begin{{center}}\\textit{{{LatexEscape(chapter.Subtitle)}}}\\end{{center}}");
            }
            for (int si = 0; si < chapter.Scenes.Count; si++)
            {
                if (si > 0) sb.AppendLine($"\\begin{{center}}{separator}\\end{{center}}");
                AppendLatexScene(sb, chapter.Scenes[si], latexPreset, si == 0);
            }
        }

        foreach (var matter in options.Matter.Where(m => m.Placement == "Back"))
            AppendLatexMatter(sb, matter);

        sb.AppendLine("\\end{document}");
        await File.WriteAllTextAsync(outputPath, sb.ToString(), Encoding.UTF8);
    }

    private static void AppendLatexMatter(StringBuilder sb, MatterExportContent matter)
    {
        if (!string.IsNullOrEmpty(matter.Title))
            sb.AppendLine($"\\chapter*{{{LatexEscape(matter.Title)}}}");
        else
            sb.AppendLine("\\clearpage");

        foreach (var block in ParseHtmlToBlocks(matter.HtmlContent).Where(b => b.ImagePath == null))
        {
            sb.AppendLine(LatexRuns(block.Segments));
            sb.AppendLine();
        }
    }

    private static string LatexEscape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\textbackslash{}"); break;
                case '&': sb.Append("\\&"); break;
                case '%': sb.Append("\\%"); break;
                case '$': sb.Append("\\$"); break;
                case '#': sb.Append("\\#"); break;
                case '_': sb.Append("\\_"); break;
                case '{': sb.Append("\\{"); break;
                case '}': sb.Append("\\}"); break;
                case '~': sb.Append("\\textasciitilde{}"); break;
                case '^': sb.Append("\\textasciicircum{}"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    // ─── Markdown Export ─────────────────────────────────────────────

    private static async Task ExportToMarkdownAsync(
        List<ChapterExportContent> chapters,
        ExportOptions options,
        string outputPath)
    {
        var sb = new StringBuilder();
        // Numbering runs across the whole file: two scenes each starting at 1
        // would collide in one document.
        var footnoteDefs = new List<string>();

        if (options.IncludeTitlePage)
        {
            sb.AppendLine($"# {options.Title}");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(options.Author))
            {
                sb.AppendLine($"*{options.Author}*");
                sb.AppendLine();
            }
            sb.AppendLine("---");
            sb.AppendLine();
        }

        var hasContentBefore = options.IncludeTitlePage;
        foreach (var matter in options.Matter.Where(m => m.Placement == "Front"))
        {
            AppendMarkdownMatter(sb, matter, footnoteDefs, hasContentBefore);
            hasContentBefore = true;
        }

        var separator = EscapeXml(EffectiveSeparator(options));
        for (var i = 0; i < chapters.Count; i++)
        {
            var chapter = chapters[i];

            if (i > 0 || hasContentBefore)
            {
                sb.AppendLine();
                sb.AppendLine("<div style=\"page-break-after: always;\"></div>");
                sb.AppendLine();
            }

            if (!chapter.HideHeading)
            {
                sb.AppendLine($"{(chapter.IsVolume ? "#" : "##")} {chapter.Heading}");
                sb.AppendLine();
                if (!string.IsNullOrWhiteSpace(chapter.Subtitle))
                {
                    sb.AppendLine($"*{chapter.Subtitle}*");
                    sb.AppendLine();
                }
            }

            for (var si = 0; si < chapter.Scenes.Count; si++)
            {
                if (si > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine($"<p style=\"text-align: center; margin: 1.5em 0;\">{separator}</p>");
                    sb.AppendLine();
                }

                var scene = chapter.Scenes[si];
                AppendMarkdownScene(sb, scene, footnoteDefs);
            }
        }

        foreach (var matter in options.Matter.Where(m => m.Placement == "Back"))
            AppendMarkdownMatter(sb, matter, footnoteDefs, chapters.Count > 0 || hasContentBefore);

        // Definitions go at the end of the file, which is where every Markdown
        // renderer expects to find them.
        if (footnoteDefs.Count > 0)
        {
            sb.AppendLine();
            foreach (var (note, index) in footnoteDefs.Select((n, i) => (n, i)))
                sb.AppendLine($"[^{index + 1}]: {note.ReplaceLineEndings(" ")}");
        }

        await File.WriteAllTextAsync(outputPath, sb.ToString(), Encoding.UTF8);
    }

    private static async Task ExportToEditableMarkdownAsync(
        List<ChapterExportContent> chapters, string outputPath)
    {
        var sb = new StringBuilder();
        var notes = new List<string>();
        foreach (var chapter in chapters.Where(c => !c.IsVolume))
        {
            sb.AppendLine("# " + EditableMarkdownTitle(chapter.Title));
            sb.AppendLine();
            foreach (var scene in chapter.Scenes)
            {
                sb.AppendLine("## " + EditableMarkdownTitle(scene.Title));
                sb.AppendLine();
                var firstNote = notes.Count;
                var prose = new StringBuilder();
                AppendMarkdownScene(prose, scene, notes);
                foreach (var line in prose.ToString().ReplaceLineEndings("\n").Split('\n'))
                {
                    // Headings and ornament lines in prose are not manuscript boundaries.
                    if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^#{1,6}\s|^\s*#\s*$|^\s*(\*\s*){3,}\s*$|^\s*-{3,}\s*$|^\s*_{3,}\s*$"))
                        sb.Append('\\');
                    sb.AppendLine(line);
                }
                for (var i = firstNote; i < notes.Count; i++)
                    sb.AppendLine($"[^{i + 1}]: {notes[i].ReplaceLineEndings(" ")}");
                if (notes.Count > firstNote) sb.AppendLine();
            }
        }
        await File.WriteAllTextAsync(outputPath, sb.ToString(), Encoding.UTF8);
    }

    private static string EditableMarkdownTitle(string title)
    {
        var encoded = System.Net.WebUtility.HtmlEncode(title)
            .Replace("*", "&#42;").Replace("~", "&#126;")
            .Replace("\r", "&#13;").Replace("\n", "&#10;");
        return encoded.Length == 0 ? "&#32;" : encoded;
    }

    private static void AppendMarkdownMatter(
        StringBuilder sb, MatterExportContent matter, List<string> footnoteDefs, bool pageBreakBefore)
    {
        if (pageBreakBefore)
        {
            sb.AppendLine();
            sb.AppendLine("<div style=\"page-break-after: always;\"></div>");
            sb.AppendLine();
        }
        if (!string.IsNullOrEmpty(matter.Title))
        {
            sb.AppendLine($"## {matter.Title}");
            sb.AppendLine();
        }
        AppendMarkdownScene(sb, new SceneExportContent { HtmlContent = matter.HtmlContent }, footnoteDefs);
    }

    /// <summary>
    /// Markdown footnote syntax: a <c>[^n]</c> reference where the anchor sat,
    /// with the note itself collected for the definition list at the end of the
    /// document. Numbering runs across the whole file, because two scenes each
    /// starting at 1 would collide in one document.
    /// </summary>
    /// <remarks>
    /// A line break is written as <paramref name="lineBreak"/>: the block it
    /// sits in decides the form, because a second line has to stay inside a
    /// quote, a list item or an indented verse block to belong to it.
    /// </remarks>
    private static string SegmentsToMarkdown(
        List<InlineSegment> segments, List<string>? footnoteDefs, string lineBreak)
    {
        var sb = new StringBuilder();
        foreach (var seg in segments)
        {
            if (seg.LineBreak)
            {
                sb.Append(lineBreak);
                continue;
            }
            if (seg.FootnoteText != null)
            {
                if (footnoteDefs == null) continue;
                footnoteDefs.Add(seg.FootnoteText);
                sb.Append("[^").Append(footnoteDefs.Count).Append(']');
                continue;
            }
            var body = seg.Strike ? $"~~{seg.Text}~~" : seg.Text;
            if (seg.Bold && seg.Italic)
                sb.Append($"***{body}***");
            else if (seg.Bold)
                sb.Append($"**{body}**");
            else if (seg.Italic)
                sb.Append($"*{body}*");
            else
                sb.Append(body);
        }
        return sb.ToString();
    }

    private static void AppendLatexScene(StringBuilder sb, SceneExportContent scene, Models.ExportPreset latexPreset, bool isFirst)
    {
        // A run of list items becomes one itemize/enumerate environment
        // rather than one per item, which LaTeX renders as a stack of
        // single-entry lists.
        var openList = ListKind.None;
        var latexFirst = isFirst;
        foreach (var block in ParseHtmlToBlocks(
            scene.HtmlContent, scene.Footnotes))
        {
            if (block.ImagePath != null)
            {
                var safePath = LatexEscape(block.ImagePath.Replace('\\', '/'));
                sb.AppendLine("\\begin{figure}[h]\\centering");
                sb.AppendLine(
                    $"\\includegraphics[width=\\linewidth]{{{safePath}}}");
                if (block.ImageAlt.Length > 0)
                    sb.AppendLine($"\\caption*{{{LatexEscape(block.ImageAlt)}}}");
                sb.AppendLine("\\end{figure}");
                continue;
            }
            var body = LatexRuns(block.Segments);

            if (block.List != openList)
            {
                if (openList != ListKind.None)
                    sb.AppendLine(openList == ListKind.Number
                        ? "\\end{enumerate}" : "\\end{itemize}");
                if (block.List != ListKind.None)
                    sb.AppendLine(block.List == ListKind.Number
                        ? "\\begin{enumerate}" : "\\begin{itemize}");
                openList = block.List;
            }

            if (block.List != ListKind.None)
            {
                sb.AppendLine($"\\item {body}");
                continue;
            }

            // lettrine sets the initial and the small-caps lead-in in
            // one command, preserving inline formatting and footnotes.
            var opener = latexFirst && latexPreset.DropCap && block.StyleId == null
                ? SplitOpenerSegments(block.Segments, latexPreset.LeadInSmallCapsWords)
                : null;
            latexFirst = false;

            sb.AppendLine(opener != null
                ? $"\\lettrine{{{LatexSegment(opener.Initial)}}}"
                    + $"{{{LatexRuns(opener.LeadIn)}}}"
                    + LatexRuns(opener.Tail)
                : block.StyleId switch
                {
                    "heading" => $"\\section*{{{body}}}",
                    "subheading" => $"\\subsection*{{{body}}}",
                    "blockquote" => $"\\begin{{quote}}{body}\\end{{quote}}",
                    "poetry" => $"\\begin{{verse}}{body}\\end{{verse}}",
                    _ => body,
                });
            sb.AppendLine();
        }
        // A scene that ends inside a list still has to close it.
        if (openList != ListKind.None)
            sb.AppendLine(openList == ListKind.Number
                ? "\\end{enumerate}" : "\\end{itemize}");
    }

    /// <summary>
    /// A paragraph's runs as LaTeX, each line break the writer typed a
    /// <c>\\</c>. Inside <c>verse</c> that is the line separator the
    /// environment expects; elsewhere it is a line break without a new
    /// paragraph.
    /// </summary>
    private static string LatexRuns(List<InlineSegment> segments)
    {
        var lines = new List<string> { string.Empty };
        foreach (var seg in segments)
        {
            if (seg.LineBreak) lines.Add(string.Empty);
            else lines[^1] += LatexSegment(seg);
        }
        return LatexLines(lines);
    }

    /// <summary>
    /// Lines joined with <c>\\</c>. An empty line becomes <c>\mbox{}</c>,
    /// because two breaks in a row with nothing between them are a LaTeX error
    /// ("There's no line here to end") rather than an empty line.
    /// </summary>
    private static string LatexLines(IReadOnlyList<string> lines) =>
        lines.Count == 1
            ? lines[0]
            : string.Join("\\\\" + Environment.NewLine, lines.Select(line => line.Length == 0 ? "\\mbox{}" : line));

    private static string LatexSegment(InlineSegment seg)
    {
        // LaTeX has had this all along: a real footnote, set
        // at the foot of whatever page the anchor lands on.
        if (seg.FootnoteText != null)
            return $"\\footnote{{{LatexEscape(seg.FootnoteText)}}}";
        var t = LatexEscape(seg.Text);
        if (seg.Strike) t = $"\\sout{{{t}}}";
        if (seg.Bold && seg.Italic) return $"\\textbf{{\\textit{{{t}}}}}";
        if (seg.Bold) return $"\\textbf{{{t}}}";
        if (seg.Italic) return $"\\textit{{{t}}}";
        return t;
    }

    /// <summary>Same line ending as the rest of the file, which is written line by line.</summary>
    private static readonly string MarkdownHardBreak = "\\" + Environment.NewLine;

    private static void AppendMarkdownScene(StringBuilder sb, SceneExportContent scene, List<string> footnoteDefs)
    {
        // Ordered items number from one per run, so two lists in a scene
        // do not continue each other's count.
        var ordinal = 0;
        foreach (var block in ParseHtmlToBlocks(scene.HtmlContent, scene.Footnotes))
        {
            if (block.ImagePath != null)
            {
                sb.AppendLine($"![{block.ImageAlt}]({block.ImagePath})");
                sb.AppendLine();
                continue;
            }

            if (block.List != ListKind.None)
            {
                ordinal = block.List == ListKind.Number ? ordinal + 1 : 0;
                var marker = block.List == ListKind.Number ? $"{ordinal}. " : "- ";
                // The next line is indented to the item's text, so it stays in the item.
                var item = SegmentsToMarkdown(
                    block.Segments, footnoteDefs, MarkdownHardBreak + new string(' ', marker.Length));
                sb.AppendLine(marker + item);
                sb.AppendLine();
                continue;
            }

            ordinal = 0;
            // CommonMark's backslash hard break, which the parser behind the
            // app's own Markdown import reads as a line break. A heading is one
            // line by definition and verse is an indented block whose newlines
            // are already kept, so those two take a space and a plain newline.
            var lineBreak = block.StyleId switch
            {
                "heading" or "subheading" => " ",
                "blockquote" => MarkdownHardBreak + "> ",
                "poetry" => Environment.NewLine + "    ",
                _ => MarkdownHardBreak
            };
            var text = SegmentsToMarkdown(block.Segments, footnoteDefs, lineBreak);
            sb.AppendLine(block.StyleId switch
            {
                "heading" => $"# {text}",
                "subheading" => $"## {text}",
                "blockquote" => $"> {text}",
                "poetry" => $"    {text}",
                _ => text,
            });
            sb.AppendLine();
        }
    }
}
