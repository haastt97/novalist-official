using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Novalist.Core.Services;

/// <summary>
/// One paragraph read out of an imported file, with whatever structural hint the
/// source gave. <see cref="HeadingLevel"/> is 0 for body text, 1 for a top-level
/// heading, 2 for the next level down, and so on.
/// </summary>
public sealed class ImportedParagraph
{
    public string Text { get; init; } = string.Empty;
    public int HeadingLevel { get; init; }

    /// <summary>Text runs with the semantic formatting the source carried.
    /// Empty for plain-text formats, whose <see cref="Text"/> is the sole run.</summary>
    public IReadOnlyList<ImportedTextRun> Runs { get; init; } = [];

    public ImportedListKind ListKind { get; init; }
    public int ListLevel { get; init; }
    public ImportedTextAlignment Alignment { get; init; }
    public ImportedParagraphStyle Style { get; init; }

    /// <summary>True when the paragraph is a scene-break ornament rather than
    /// prose - a line of asterisks, a horizontal rule, a lone hash.</summary>
    public bool IsSceneBreak { get; init; }
}

/// <summary>Everything read out of one manuscript file.</summary>
public sealed class ManuscriptDocument
{
    public IReadOnlyList<ImportedParagraph> Paragraphs { get; init; } = [];

    /// <summary>Format the reader recognised: "docx", "odt", "epub", "markdown",
    /// "text", "rtf", or "" when nothing could be read.</summary>
    public string Format { get; init; } = string.Empty;

    public bool IsEmpty => Paragraphs.Count == 0;
}

/// <summary>
/// Reads a manuscript out of the file formats writers actually arrive with.
///
/// The job here is only to recover paragraphs and their heading level -
/// splitting those into chapters and scenes is <see cref="ManuscriptSplitter"/>'s
/// problem. Keeping the two apart means a new format is a reader, not a rewrite
/// of the structure heuristics.
///
/// Every reader is tolerant: an unreadable or unrecognised file yields an empty
/// document rather than throwing, because the writer did not author it and
/// "nothing could be read" is the useful answer.
/// </summary>
public static partial class ManuscriptReader
{
    private static readonly XNamespace W =
        "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace Text =
        "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static readonly XNamespace Style =
        "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
    private static readonly XNamespace Fo =
        "urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0";

    [GeneratedRegex(@"^\s*(\*\s*){3,}\s*$|^\s*#\s*$|^\s*-{3,}\s*$|^\s*_{3,}\s*$", RegexOptions.Compiled)]
    private static partial Regex SceneBreakRegex();

    [GeneratedRegex(@"\*\*\*(.+?)\*\*\*|\*\*(.+?)\*\*|~~(.+?)~~|\*([^*]+?)\*", RegexOptions.Singleline)]
    private static partial Regex MarkdownInlineRegex();

    /// <summary>Formats the importer can read, by extension.</summary>
    public static IReadOnlyList<string> SupportedExtensions { get; } =
        [".docx", ".odt", ".epub", ".md", ".markdown", ".txt", ".rtf"];

    /// <summary>
    /// Reads a manuscript. The format is chosen by extension; an extension the
    /// importer does not know yields an empty document.
    /// </summary>
    public static ManuscriptDocument Read(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new ManuscriptDocument();

        try
        {
            return Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".docx" => ReadDocx(path),
                ".odt" => ReadOdt(path),
                ".epub" => ReadEpub(path),
                ".md" or ".markdown" => ReadMarkdown(File.ReadAllText(path)),
                ".txt" => ReadPlainText(File.ReadAllText(path)),
                ".rtf" => ReadRtf(File.ReadAllBytes(path)),
                _ => new ManuscriptDocument()
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException
            or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return new ManuscriptDocument();
        }
    }

    // ── Word ──

    private static ManuscriptDocument ReadDocx(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("word/document.xml");
        if (entry == null)
            return new ManuscriptDocument();

        using var stream = entry.Open();
        var document = XDocument.Load(stream);

        var paragraphs = new List<ImportedParagraph>();
        foreach (var p in document.Descendants(W + "p"))
        {
            // Deleted runs are text the author already removed; importing them
            // would resurrect cut prose.
            var runs = new List<ImportedTextRun>();
            foreach (var r in p.Descendants(W + "r").Where(r => !r.Ancestors(W + "del").Any()))
            {
                var rPr = r.Element(W + "rPr");
                var bold = IsDocxFlagOn(rPr, "b");
                var italic = IsDocxFlagOn(rPr, "i");
                var strike = IsDocxFlagOn(rPr, "strike");
                var sb = new StringBuilder();
                foreach (var child in r.Elements())
                {
                    if (child.Name == W + "t")
                        sb.Append(child.Value);
                    else if (child.Name == W + "br" && child.Attribute(W + "type")?.Value is not ("page" or "column"))
                        sb.Append('\n');
                    else if (child.Name == W + "cr")
                        sb.Append('\n');
                    else if (child.Name == W + "tab")
                        sb.Append('\t');
                }
                if (sb.Length > 0)
                    runs.Add(new ImportedTextRun(sb.ToString(), Bold: bold, Italic: italic, Strike: strike));
            }

            paragraphs.Add(BuildFromRuns(runs, HeadingLevelFromDocxStyle(p)));
        }

        return Done(paragraphs, "docx");
    }

    private static bool IsDocxFlagOn(XElement? rPr, string name)
    {
        var el = rPr?.Element(W + name);
        if (el == null) return false;
        var val = el.Attribute(W + "val")?.Value;
        return val == null
            || (!val.Equals("0", StringComparison.Ordinal)
                && !val.Equals("false", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Word's built-in heading styles are named "Heading1".."Heading9" in the
    /// style id regardless of the interface language, so this works on a German
    /// or Chinese Word document too.
    /// </summary>
    private static int HeadingLevelFromDocxStyle(XElement paragraph)
    {
        var style = paragraph
            .Element(W + "pPr")?
            .Element(W + "pStyle")?
            .Attribute(W + "val")?.Value;

        if (string.IsNullOrEmpty(style))
            return 0;

        var match = Regex.Match(style, @"^Heading(\d)$", RegexOptions.IgnoreCase);
        return match.Success ? int.Parse(match.Groups[1].Value) : 0;
    }

    // ── OpenDocument ──

    private static ManuscriptDocument ReadOdt(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("content.xml");
        if (entry == null)
            return new ManuscriptDocument();

        using var stream = entry.Open();
        var document = XDocument.Load(stream);

        var styles = ParseOdtStyles(document);
        var paragraphs = new List<ImportedParagraph>();
        foreach (var node in document.Descendants()
            .Where(e => e.Name == Text + "p" || e.Name == Text + "h"))
        {
            var level = node.Name == Text + "h"
                && int.TryParse((string?)node.Attribute(Text + "outline-level"), out var parsed)
                ? parsed
                : 0;
            var runs = new List<ImportedTextRun>();
            CollectOdtRuns(node, styles, false, false, false, runs);
            paragraphs.Add(BuildFromRuns(runs, level));
        }

        return Done(paragraphs, "odt");
    }

    private static Dictionary<string, (bool Bold, bool Italic, bool Strike)> ParseOdtStyles(XDocument document)
    {
        var result = new Dictionary<string, (bool, bool, bool)>(StringComparer.Ordinal);
        foreach (var style in document.Descendants(Style + "style"))
        {
            var name = (string?)style.Attribute(Style + "name");
            var props = style.Element(Style + "text-properties");
            if (string.IsNullOrEmpty(name) || props == null) continue;
            var bold = string.Equals((string?)props.Attribute(Fo + "font-weight"), "bold", StringComparison.OrdinalIgnoreCase);
            var italic = string.Equals((string?)props.Attribute(Fo + "font-style"), "italic", StringComparison.OrdinalIgnoreCase);
            var strikeAttr = (string?)props.Attribute(Style + "text-line-through-style");
            var strike = !string.IsNullOrEmpty(strikeAttr) && !strikeAttr.Equals("none", StringComparison.OrdinalIgnoreCase);
            if (bold || italic || strike)
                result[name] = (bold, italic, strike);
        }
        return result;
    }

    private static void CollectOdtRuns(
        XElement element,
        IReadOnlyDictionary<string, (bool Bold, bool Italic, bool Strike)> styles,
        bool bold, bool italic, bool strike,
        List<ImportedTextRun> runs)
    {
        foreach (var child in element.Nodes())
        {
            if (child is XText textNode)
            {
                if (textNode.Value.Length > 0)
                    runs.Add(new ImportedTextRun(textNode.Value, Bold: bold, Italic: italic, Strike: strike));
                continue;
            }
            if (child is not XElement el) continue;

            if (el.Name == Text + "line-break")
                runs.Add(new ImportedTextRun("\n", Bold: bold, Italic: italic, Strike: strike));
            else if (el.Name == Text + "s")
            {
                var count = int.TryParse((string?)el.Attribute(Text + "c"), out var parsed) && parsed > 0 ? parsed : 1;
                runs.Add(new ImportedTextRun(new string(' ', count), Bold: bold, Italic: italic, Strike: strike));
            }
            else if (el.Name == Text + "tab")
                runs.Add(new ImportedTextRun("\t", Bold: bold, Italic: italic, Strike: strike));
            else
            {
                var nextBold = bold;
                var nextItalic = italic;
                var nextStrike = strike;
                if (el.Name == Text + "span"
                    && (string?)el.Attribute(Text + "style-name") is { } styleName
                    && styles.TryGetValue(styleName, out var style))
                {
                    nextBold |= style.Bold;
                    nextItalic |= style.Italic;
                    nextStrike |= style.Strike;
                }
                CollectOdtRuns(el, styles, nextBold, nextItalic, nextStrike, runs);
            }
        }
    }

    // ── EPUB ──

    private static ManuscriptDocument ReadEpub(string path)
    {
        using var zip = ZipFile.OpenRead(path);

        // Spine order matters: reading entries alphabetically would shuffle
        // chapter 10 in front of chapter 2.
        var documents = SpineOrder(zip);
        var paragraphs = new List<ImportedParagraph>();

        foreach (var name in documents)
        {
            var entry = zip.GetEntry(name);
            if (entry == null)
                continue;

            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            paragraphs.AddRange(ReadXhtmlBlocks(reader.ReadToEnd()));
        }

        return Done(paragraphs, "epub");
    }

    /// <summary>
    /// Content documents in spine order. Falls back to every .xhtml/.html entry
    /// sorted by name when the package cannot be read - out of order beats
    /// importing nothing.
    /// </summary>
    private static List<string> SpineOrder(ZipArchive zip)
    {
        try
        {
            var containerEntry = zip.GetEntry("META-INF/container.xml");
            if (containerEntry != null)
            {
                using var containerStream = containerEntry.Open();
                var container = XDocument.Load(containerStream);
                var opfPath = container.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "rootfile")?
                    .Attribute("full-path")?.Value;

                var opfEntry = opfPath == null ? null : zip.GetEntry(opfPath);
                if (opfEntry != null)
                {
                    using var opfStream = opfEntry.Open();
                    var opf = XDocument.Load(opfStream);
                    var baseDir = Path.GetDirectoryName(opfPath)?.Replace('\\', '/') ?? string.Empty;

                    var manifest = opf.Descendants()
                        .Where(e => e.Name.LocalName == "item")
                        .ToDictionary(
                            e => (string?)e.Attribute("id") ?? string.Empty,
                            e => (string?)e.Attribute("href") ?? string.Empty);

                    var ordered = new List<string>();
                    foreach (var itemref in opf.Descendants().Where(e => e.Name.LocalName == "itemref"))
                    {
                        var id = (string?)itemref.Attribute("idref");
                        if (id != null && manifest.TryGetValue(id, out var href) && href.Length > 0)
                            ordered.Add(baseDir.Length > 0 ? $"{baseDir}/{href}" : href);
                    }

                    if (ordered.Count > 0)
                        return ordered;
                }
            }
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException)
        {
            // Fall through to the name-sorted fallback.
        }

        return zip.Entries
            .Select(e => e.FullName)
            .Where(n => n.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase)
                || n.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Pulls block-level text out of XHTML without a DOM: headings keep their
    /// level, line breaks and inline formatting survive into structured runs.
    /// </summary>
    private static IEnumerable<ImportedParagraph> ReadXhtmlBlocks(string html)
    {
        var blocks = Regex.Matches(
            html,
            @"<(h[1-6]|p|div)\b[^>]*>(?<body>.*?)</\1>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

        foreach (Match block in blocks)
        {
            var tag = block.Groups[1].Value.ToLowerInvariant();
            var level = tag.Length == 2 && tag[0] == 'h' ? tag[1] - '0' : 0;
            // Source newlines inside XHTML are whitespace, not <br/> breaks.
            var normalizedBody = block.Groups["body"].Value
                .Replace("\r\n", " ", StringComparison.Ordinal)
                .Replace('\r', ' ')
                .Replace('\n', ' ');
            var runs = ExportProse.ParseInlineFormatting(normalizedBody)
                .Select(seg => new ImportedTextRun(seg.Text, Bold: seg.Bold, Italic: seg.Italic, Strike: seg.Strike))
                .ToList();
            yield return BuildFromRuns(runs, level);
        }
    }

    // ── Markdown ──

    internal static ManuscriptDocument ReadMarkdown(string content)
    {
        var paragraphs = new List<ImportedParagraph>();
        var buffer = new StringBuilder();
        var pendingBreak = false;

        void FlushBuffer()
        {
            if (buffer.Length == 0)
                return;
            paragraphs.Add(BuildFromRuns(ParseMarkdownInline(buffer.ToString()), 0, recognizeSceneBreak: false));
            buffer.Clear();
            pendingBreak = false;
        }

        foreach (var rawLine in SplitLines(content))
        {
            var line = rawLine.TrimEnd();

            if (line.Trim().Length == 0)
            {
                FlushBuffer();
                continue;
            }

            var heading = Regex.Match(line, @"^(#{1,6})\s+(.*)$");
            if (heading.Success)
            {
                FlushBuffer();
                var runs = ParseMarkdownInline(heading.Groups[2].Value);
                for (var i = 0; i < runs.Count; i++)
                    runs[i] = runs[i] with { Text = System.Net.WebUtility.HtmlDecode(runs[i].Text) };
                paragraphs.Add(BuildFromRuns(runs, heading.Groups[1].Value.Length, recognizeSceneBreak: false));
                continue;
            }

            if (SceneBreakRegex().IsMatch(line))
            {
                FlushBuffer();
                paragraphs.Add(new ImportedParagraph { IsSceneBreak = true });
                continue;
            }

            var endsWithBackslash = line.EndsWith('\\');
            var endsWithTwoSpaces = !endsWithBackslash && rawLine.EndsWith("  ", StringComparison.Ordinal);
            var text = endsWithBackslash ? line[..^1].Trim() : line.Trim();

            // A wrapped paragraph continues until a blank line; trailing \ or
            // two trailing spaces preserve a Shift+Enter hard break.
            if (buffer.Length > 0)
                buffer.Append(pendingBreak ? '\n' : ' ');
            buffer.Append(Regex.Replace(text, @"^\\(?=[#*_\-\s])", ""));
            pendingBreak = endsWithBackslash || endsWithTwoSpaces;
        }

        FlushBuffer();
        return Done(paragraphs, "markdown");
    }

    private static List<ImportedTextRun> ParseMarkdownInline(string text)
    {
        var runs = new List<ImportedTextRun>();
        var pos = 0;
        foreach (Match match in MarkdownInlineRegex().Matches(text))
        {
            if (match.Index > pos)
                runs.Add(new ImportedTextRun(text[pos..match.Index]));
            if (match.Groups[1].Success)
                runs.Add(new ImportedTextRun(match.Groups[1].Value, Bold: true, Italic: true));
            else if (match.Groups[2].Success)
                runs.Add(new ImportedTextRun(match.Groups[2].Value, Bold: true));
            else if (match.Groups[3].Success)
                runs.Add(new ImportedTextRun(match.Groups[3].Value, Strike: true));
            else
                runs.Add(new ImportedTextRun(match.Groups[4].Value, Italic: true));
            pos = match.Index + match.Length;
        }
        if (pos < text.Length)
            runs.Add(new ImportedTextRun(text[pos..]));
        return runs;
    }

    // ── Plain text ──

    internal static ManuscriptDocument ReadPlainText(string content)
    {
        var paragraphs = new List<ImportedParagraph>();
        foreach (var rawLine in SplitLines(content))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            paragraphs.Add(SceneBreakRegex().IsMatch(line)
                ? new ImportedParagraph { IsSceneBreak = true }
                : Build(line, 0));
        }

        return Done(paragraphs, "text");
    }

    // ── RTF ──

    /// <summary>Reads RTF through the stateful decoder used by both standalone
    /// manuscripts and Scrivener document files.</summary>
    internal static ManuscriptDocument ReadRtf(string content)
        => RtfDocumentReader.Read(content);

    internal static ManuscriptDocument ReadRtf(byte[] content)
        => RtfDocumentReader.Read(content);

    // ── Shared ──

    private static IEnumerable<string> SplitLines(string content) =>
        content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static ImportedParagraph Build(string text, int headingLevel)
    {
        var trimmed = (text ?? string.Empty).Trim();
        return SceneBreakRegex().IsMatch(trimmed)
            ? new ImportedParagraph { IsSceneBreak = true }
            : new ImportedParagraph { Text = trimmed, HeadingLevel = headingLevel };
    }

    private static ImportedParagraph BuildFromRuns(
        List<ImportedTextRun> runs, int headingLevel, bool recognizeSceneBreak = true)
    {
        // Trim leading/trailing whitespace across run boundaries so paragraph
        // text and runs agree without stripping internal line breaks.
        var start = 0;
        var end = runs.Count - 1;
        while (start <= end && string.IsNullOrWhiteSpace(runs[start].Text)) start++;
        while (end >= start && string.IsNullOrWhiteSpace(runs[end].Text)) end--;
        if (start > end)
            return new ImportedParagraph { Text = string.Empty, HeadingLevel = headingLevel };

        var trimmed = new List<ImportedTextRun>(end - start + 1);
        for (var i = start; i <= end; i++)
        {
            var text = runs[i].Text;
            if (i == start) text = text.TrimStart();
            if (i == end) text = text.TrimEnd();
            if (text.Length > 0)
                trimmed.Add(runs[i] with { Text = text });
        }

        var full = string.Concat(trimmed.Select(r => r.Text));
        return recognizeSceneBreak && SceneBreakRegex().IsMatch(full)
            ? new ImportedParagraph { IsSceneBreak = true }
            : new ImportedParagraph { Text = full, HeadingLevel = headingLevel, Runs = trimmed };
    }

    /// <summary>Drops the empty paragraphs every format produces and stamps the
    /// format that was read.</summary>
    private static ManuscriptDocument Done(List<ImportedParagraph> paragraphs, string format) =>
        new()
        {
            Paragraphs = paragraphs
                .Where(p => p.IsSceneBreak || p.HeadingLevel > 0 || p.Text.Length > 0)
                .ToList(),
            Format = format
        };
}
