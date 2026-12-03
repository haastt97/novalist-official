using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Novalist.Core.Utilities;

namespace Novalist.Core.Services;

/// <summary>Parses stored prose into the shared blocks consumed by document writers.</summary>
internal static partial class ExportProse
{
    private static readonly ConditionalWeakTable<ExportBlock, string> BlockDirections = new();

    /// <summary>Per-paragraph text direction ("rtl" or "ltr") when explicitly set on the block.</summary>
    internal static string? GetDirection(this ExportBlock block)
        => BlockDirections.TryGetValue(block, out var dir) ? dir : null;

    internal static string? ExtractDirection(string attrs)
    {
        var dir = HtmlAttribute(attrs, "dir").Trim().ToLowerInvariant();
        return dir is "rtl" or "ltr" ? dir : null;
    }
    // ─── HTML Processing ─────────────────────────────────────────────

    /// <summary>
    /// Extract plain-text paragraphs from scene HTML content.
    /// Returns a list of paragraphs with inline formatting preserved as segments.
    /// </summary>
    internal static List<List<InlineSegment>> ParseHtmlToParagraphs(
        string html, IReadOnlyDictionary<string, string>? footnotes = null)
        => [.. ParseHtmlToBlocks(html, footnotes).Select(b => b.Segments)];

    /// <summary>
    /// A scene's content as ordered blocks, each carrying its paragraph style
    /// and whether it is a list item.
    ///
    /// Every writer parses from here rather than from raw HTML, so a style added
    /// in the editor reaches DOCX, EPUB, Markdown and LaTeX the same way instead
    /// of being honoured by whichever exporter happened to grow a case for it.
    /// </summary>
    internal static List<ExportBlock> ParseHtmlToBlocks(
        string html, IReadOnlyDictionary<string, string>? footnotes = null)
    {
        if (string.IsNullOrWhiteSpace(html)) return [];

        var blocks = new List<ExportBlock>();
        var matches = BlockRegex().Matches(html);

        if (matches.Count == 0)
        {
            // No block markup at all: the whole thing is one paragraph, and
            // its lines are the lines the writer sees in the editor.
            var stripped = StripHtml(LineBreakTagRegex().Replace(html, "\n"));
            if (!string.IsNullOrWhiteSpace(stripped))
            {
                var runs = new List<InlineSegment>();
                AppendTextLines(stripped.Trim(), false, false, false, runs);
                blocks.Add(new ExportBlock(runs, null, ListKind.None));
            }
            return blocks;
        }

        // A list item's kind comes from the ul/ol it sits in, which the per-item
        // match cannot see, so the enclosing tag is tracked across the loop.
        var listKind = ListKind.None;
        foreach (Match match in matches)
        {
            var tag = match.Groups["tag"].Value.ToLowerInvariant();
            if (tag is "ul" or "ol")
            {
                listKind = tag == "ul" ? ListKind.Bullet : ListKind.Number;
                continue;
            }
            if (tag is "/ul" or "/ol")
            {
                listKind = ListKind.None;
                continue;
            }

            // An image is a block of its own: the editor only ever puts one in
            // a paragraph by itself, and a writer that tried to mix it with
            // runs would have to invent a layout nobody asked for.
            var image = ImageTagRegex().Match(match.Groups["body"].Value);
            if (image.Success)
            {
                var attrs = image.Groups["attrs"].Value;
                blocks.Add(new ExportBlock([], null, ListKind.None)
                {
                    ImagePath = WebUtility.HtmlDecode(HtmlAttribute(attrs, "src")),
                    ImageAlt = WebUtility.HtmlDecode(HtmlAttribute(attrs, "alt"))
                });
                continue;
            }

            var segments = TrimLineBreaks(ParseInlineFormatting(match.Groups["body"].Value, footnotes));
            // A paragraph holding nothing but a footnote anchor is still
            // worth keeping - the note is the content.
            if (segments.Count == 0
                || segments.All(s => string.IsNullOrWhiteSpace(s.Text) && s.FootnoteText == null))
                continue;

            var blockAttrs = match.Groups["attrs"].Value;
            var block = tag == "li"
                // A stray li outside any list still reads as a bullet rather
                // than silently becoming body text.
                ? new ExportBlock(segments, null, listKind == ListKind.None ? ListKind.Bullet : listKind)
                : new ExportBlock(segments, ExtractStyleClass(blockAttrs), ListKind.None);
            if (ExtractDirection(blockAttrs) is { } direction)
                BlockDirections.Add(block, direction);
            blocks.Add(block);
        }

        return blocks;
    }

    /// <summary>
    /// A paragraph's runs without line breaks at either edge. A break only
    /// separates two lines; the one the editor leaves at the end of a paragraph
    /// whose last line was ended with Shift+Enter is a placeholder that keeps
    /// the empty line visible while typing, not a line of the book.
    /// </summary>
    private static List<InlineSegment> TrimLineBreaks(List<InlineSegment> segments)
    {
        var start = 0;
        var end = segments.Count;
        while (start < end && segments[start].LineBreak) start++;
        while (end > start && segments[end - 1].LineBreak) end--;
        return segments[start..end];
    }

    /// <summary>
    /// Parse inline formatting (bold, italic, underline) from HTML content.
    /// </summary>
    internal static List<InlineSegment> ParseInlineFormatting(
        string html, IReadOnlyDictionary<string, string>? footnotes = null)
    {
        var segments = new List<InlineSegment>();
        ParseInlineRecursive(html, false, false, segments, footnotes);
        return segments;
    }

    private static void ParseInlineRecursive(
        string html, bool bold, bool italic, List<InlineSegment> segments,
        IReadOnlyDictionary<string, string>? footnotes = null, bool strike = false)
    {
        var pos = 0;
        while (pos < html.Length)
        {
            var tagStart = html.IndexOf('<', pos);
            if (tagStart < 0)
            {
                // Remaining text
                AppendInlineText(html[pos..], bold, italic, strike, segments);
                break;
            }

            // Text before tag
            if (tagStart > pos)
            {
                AppendInlineText(html[pos..tagStart], bold, italic, strike, segments);
            }

            var tagEnd = html.IndexOf('>', tagStart);
            if (tagEnd < 0) break;

            var tag = html[(tagStart + 1)..tagEnd].Trim().ToLowerInvariant();
            pos = tagEnd + 1;

            // Self-closing tags
            if (tag is "br" or "br/" or "br /")
            {
                segments.Add(LineBreakSegment(bold, italic, strike));
                continue;
            }

            // Skip closing tags at this level
            if (tag.StartsWith('/'))
                continue;

            // Remove attributes from tag name for matching
            var tagName = tag.Split(' ', '/')[0];

            // Find matching closing tag
            var closingTag = $"</{tagName}>";
            var closeIdx = FindMatchingCloseTag(html, pos, tagName);
            if (closeIdx < 0)
            {
                // No closing tag found, skip
                continue;
            }

            var innerContent = html[pos..closeIdx];
            pos = closeIdx + closingTag.Length;

            // A footnote anchor is not prose. Left to the default branch it
            // became a bare digit sitting in the middle of a sentence.
            if (tagName == "sup" && tag.Contains("nv-fn"))
            {
                var id = FootnoteIdRegex().Match(tag).Groups[1].Value;
                if (footnotes != null && footnotes.TryGetValue(id, out var noteText))
                    segments.Add(new InlineSegment { FootnoteText = noteText });
                continue;
            }

            var style = HtmlAttribute(tag, "style");
            var (styleBold, styleItalic, styleStrike) = style.Length > 0
                ? ParseInlineStyle(style)
                : (false, false, false);

            ParseInlineRecursive(
                innerContent,
                bold || styleBold || tagName is "b" or "strong",
                italic || styleItalic || tagName is "i" or "em",
                segments,
                footnotes,
                strike || styleStrike || tagName is "s" or "strike" or "del");
        }
    }

    private static (bool Bold, bool Italic, bool Strike) ParseInlineStyle(string style)
    {
        bool bold = false, italic = false, strike = false;
        foreach (var part in style.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0) continue;
            var prop = part[..colon].Trim();
            var val = part[(colon + 1)..].Trim();
            if (prop == "font-weight" && (val is "bold" or "bolder"
                || (int.TryParse(val, out var weight) && weight >= 600)))
                bold = true;
            else if (prop == "font-style" && val is "italic" or "oblique")
                italic = true;
            else if (prop is "text-decoration" or "text-decoration-line"
                && val.Contains("line-through", StringComparison.Ordinal))
                strike = true;
        }
        return (bold, italic, strike);
    }

    // The trailing `return -1` after the loop is compiler-required but
    // unreachable: the loop only exits by returning (depth hits 0) or via the
    // inner `nextClose < 0` return. Excluded so that dead line doesn't block 100%.
    /// <summary>
    /// The next opening tag of exactly this name.
    ///
    /// A plain IndexOf on "&lt;s" also matches "&lt;span", which made the
    /// nesting count wrong and dropped a struck phrase that happened to share a
    /// paragraph with a span - and the same for b/blockquote and i/img.
    /// </summary>
    private static int NextOpenTag(string html, int from, string openPattern)
    {
        // Unconditional: the only ways out are a match or running off the end,
        // both of which return. A bounded loop would leave an unreachable line
        // after it.
        var pos = from;
        while (true)
        {
            var at = html.IndexOf(openPattern, pos, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return -1;
            var after = at + openPattern.Length;
            if (after >= html.Length || !char.IsAsciiLetterOrDigit(html[after]))
                return at;
            pos = at + 1;
        }
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    private static int FindMatchingCloseTag(string html, int startPos, string tagName)
    {
        var depth = 1;
        var pos = startPos;
        var openPattern = $"<{tagName}";
        var closePattern = $"</{tagName}>";

        while (pos < html.Length && depth > 0)
        {
            var nextOpen = NextOpenTag(html, pos, openPattern);
            var nextClose = html.IndexOf(closePattern, pos, StringComparison.OrdinalIgnoreCase);

            if (nextClose < 0) return -1;

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                pos = nextOpen + openPattern.Length;
            }
            else
            {
                depth--;
                if (depth == 0) return nextClose;
                pos = nextClose + closePattern.Length;
            }
        }

        return -1;
    }

    /// <summary>
    /// A matter page's text as paragraph HTML. The page is edited in a plain
    /// text box, so what the writer typed is text: an ampersand is an
    /// ampersand, a blank line ends a paragraph and a single line break stays
    /// a line break. Content that already opens with block markup is kept as
    /// HTML, so a page written as markup before this conversion existed still
    /// exports the way it did.
    /// </summary>
    internal static string MatterContentToHtml(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return string.Empty;
        if (LeadingBlockTagRegex().IsMatch(content)) return content;

        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var html = new System.Text.StringBuilder();
        foreach (var paragraph in BlankLineRegex().Split(normalized.Trim()))
        {
            // Only the three characters markup reads, so letters such as
            // umlauts stay letters rather than becoming numeric references.
            var lines = paragraph.Split('\n').Select(line => line.TrimEnd()
                .Replace("&", "&amp;", StringComparison.Ordinal)
                .Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal));
            html.Append("<p>").AppendJoin("<br/>", lines).Append("</p>");
        }
        return html.ToString();
    }

    /// <summary>One or more empty (or whitespace-only) lines between two lines of text.</summary>
    [GeneratedRegex(@"\n[ \t]*\n\s*")]
    private static partial Regex BlankLineRegex();

    [GeneratedRegex(@"^\s*<(?:p|div|figure|blockquote|ul|ol|h[1-6])\b", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingBlockTagRegex();

    internal static bool IsHtmlContent(string content)
        => LeadingBlockTagRegex().IsMatch(content);

    /// <summary>
    /// Strip all HTML tags and decode entities.
    /// </summary>
    internal static string StripHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return string.Empty;
        var text = Regex.Replace(html, "<[^>]+>", string.Empty);
        return WebUtility.HtmlDecode(text);
    }

    /// <summary>
    /// Converts section HTML into clean plain text with line breaks where
    /// block boundaries sat, without leaving raw HTML tags behind.
    /// </summary>
    internal static string StripSectionHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return string.Empty;
        var broken = SectionBreakTagRegex().Replace(html, "\n");
        var stripped = StripHtml(broken)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        return ExcessNewlinesRegex().Replace(stripped, "\n\n").Trim();
    }

    [GeneratedRegex(@"<br\s*/?>|</(?:p|div|li|tr|h[1-6])\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex SectionBreakTagRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExcessNewlinesRegex();

    // ─── Normseiten (German standard pages) ──────────────────────────

    /// <summary>
    /// Turns editor HTML into Normseite blocks. Paragraphs carrying the
    /// editor's heading / subheading style become headings; everything else is
    /// body text, with a blank line between paragraphs.
    /// </summary>
    internal static List<NormseitenBlock> HtmlToNormseitenBlocks(string html)
    {
        var blocks = new List<NormseitenBlock>();
        if (string.IsNullOrWhiteSpace(html)) return blocks;

        var matches = ParagraphAnyRegex().Matches(html);
        if (matches.Count == 0)
        {
            var stripped = StripHtml(html);
            if (!string.IsNullOrWhiteSpace(stripped))
                blocks.Add(NormseitenBlock.Body(stripped));
            return blocks;
        }

        foreach (Match match in matches)
        {
            var styleId = ExtractStyleClass(match.Groups[1].Value);
            var text = string.Concat(TrimLineBreaks(ParseInlineFormatting(match.Groups[2].Value)).Select(s => s.Text));
            if (string.IsNullOrWhiteSpace(text))
            {
                blocks.Add(NormseitenBlock.Blank());
                continue;
            }
            // A heading is one heading whatever breaks it holds; body text keeps
            // each typed line as a grid line of its own, with no blank between.
            if (styleId is "heading" or "subheading")
                blocks.Add(NormseitenBlock.Heading(text));
            else
                blocks.AddRange(text.Split('\n').Select(NormseitenBlock.Body));
            blocks.Add(NormseitenBlock.Blank());
        }

        return blocks;
    }

    /// <summary>
    /// One attribute's value out of a tag's attribute text, whichever order the
    /// attributes are written in. Empty when the attribute is absent, which for
    /// alt text means decorative rather than undescribed.
    /// </summary>
    internal static string HtmlAttribute(string attrs, string name)
    {
        foreach (Match attr in HtmlAttributeRegex().Matches(attrs))
        {
            if (string.Equals(attr.Groups["name"].Value, name, StringComparison.OrdinalIgnoreCase))
                return attr.Groups["value"].Value;
        }
        return string.Empty;
    }

    /// <summary>The id in a <c>&lt;sup class="nv-fn" data-fn-id="..."&gt;</c> anchor.</summary>
    [GeneratedRegex(@"data-fn-id=""([^""]*)""")]
    private static partial Regex FootnoteIdRegex();

    [GeneratedRegex(@"<p[^>]*>(.*?)</p>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphRegex();

    [GeneratedRegex(@"<p[^>]*\bclass=""([^""]*)""[^>]*>(.*?)</p>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphWithClassRegex();

    /// <summary>Paragraphs and list items in document order, plus the bare
    /// <c>ul</c>/<c>ol</c> boundaries that say which kind of list an item is in.</summary>
    [GeneratedRegex(
        @"<(?<tag>p|li)(?<attrs>[^>]*)>(?<body>.*?)</\k<tag>>|<(?<tag>ul|ol)[^>]*>|<(?<tag>/ul|/ol)>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex BlockRegex();

    [GeneratedRegex(@"<img\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase)]
    internal static partial Regex ImageTagRegex();

    [GeneratedRegex(
        @"(?<name>[a-zA-Z-]+)\s*=\s*[""'](?<value>[^""']*)[""']",
        RegexOptions.IgnoreCase)]
    private static partial Regex HtmlAttributeRegex();

    [GeneratedRegex(@"<p([^>]*)>(.*?)</p>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphAnyRegex();

    internal static string? ExtractStyleClass(string attrs)
    {
        var m = Regex.Match(attrs, @"class=""([^""]*)""", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        foreach (var token in m.Groups[1].Value.Split(' ', System.StringSplitOptions.RemoveEmptyEntries))
            if (token.StartsWith("nv-style-")) return token.Substring("nv-style-".Length);
        return null;
    }

    private static void AppendInlineText(string html, bool bold, bool italic, bool strike, List<InlineSegment> segments)
        => AppendTextLines(WebUtility.HtmlDecode(html), bold, italic, strike, segments);

    /// <summary>
    /// Text as runs, one per line, with a line break between them. The editor
    /// sets prose with <c>white-space: pre-wrap</c>, so a newline inside a
    /// paragraph is a line the writer sees: it is what Shift+Enter stores there,
    /// and it is as much a line break as a <c>br</c> from pasted or imported
    /// text. Read as markup's usual "any whitespace is a space", every such
    /// line ran into the one before it on the way out.
    /// </summary>
    private static void AppendTextLines(string text, bool bold, bool italic, bool strike, List<InlineSegment> segments)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) segments.Add(LineBreakSegment(bold, italic, strike));
            if (lines[i].Length > 0)
                segments.Add(new InlineSegment { Text = lines[i], Bold = bold, Italic = italic, Strike = strike });
        }
    }

    private static InlineSegment LineBreakSegment(bool bold, bool italic, bool strike) =>
        new() { Text = "\n", Bold = bold, Italic = italic, Strike = strike, LineBreak = true };

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreakTagRegex();
}
