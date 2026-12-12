using System.Text.RegularExpressions;
using Novalist.Core.Services;
using Novalist.Core.Utilities;
using Xunit;

namespace Novalist.Core.Tests.Utilities;

public class HtmlSearchTextTests
{
    [Fact]
    public void AttributedBreaksMatchCanonicalDomOffsets()
    {
        Assert.Equal("a\nb\n", new HtmlSearchText("<p>a<br class='soft' data-note='1 > 0'>b</p>").Text);
    }

    [Fact]
    public void EditorChromeIsExcludedWithoutMistakingQuotedAttributeValuesForMarkers()
    {
        var html = "<!--comment--><p title='data-editor-chrome'>one<span data-editor-chrome><b>hidden</b><br>note</span>two<br data-editor-chrome>three</p>";
        var text = new HtmlSearchText(html);
        Assert.Equal("onetwothree\n", text.Text);
        var replaced = text.Replace(new Regex("onetwo"), "done");
        Assert.Equal("<!--comment--><p title='data-editor-chrome'>done<span data-editor-chrome><b>hidden</b><br>note</span><br data-editor-chrome>three</p>", replaced.Html);
    }

    [Theory]
    [InlineData("<p></p>", "^", "<p>X</p>")]
    [InlineData("<img src='a'>", "$", "<img src='a'>X")]
    [InlineData("", "^", "X")]
    [InlineData("one<strong>two</strong>three", "one|two|three", "X<strong>X</strong>X")]
    [InlineData("<p>one<br>two</p>", "one\\ntwo", "<p>X<br></p>")]
    [InlineData("1 < 2 &amp; 3", "2 & 3", "1 < X")]
    public void ReplacementPreservesMarkupAndUsesVisibleOffsets(string html, string pattern, string expected)
    {
        var result = new HtmlSearchText(html).Replace(new Regex(pattern), "X");
        Assert.Equal(expected, result.Html);
        Assert.Equal(Regex.Matches(new HtmlSearchText(html).Text, pattern).Count, result.Count);
    }

    [Fact]
    public void ProtectedProjectionSeparatesNestedBlocksAndSkipsFootnoteMarkers()
    {
        const string marker = """<sup data-fn-id="note">1</sup>""";
        var html = $"<ul><li>Parent<ul><li>Child{marker}after</li></ul></li></ul>";
        var text = new HtmlSearchText(html, extendedBlockBoundaries: true, protectFootnotes: true);

        Assert.Equal("Parent\nChild\nafter", text.Text.TrimEnd('\n'));
        Assert.Equal(html.Replace("Child", "Revised"), text.Replace(new Regex("Child"), "Revised").Html);
    }

    [Fact]
    public void LinkedNamesKeepTheirVisibleOffsetsAcrossNestedFormatting()
    {
        const string html = """<p><span title='data-entity-id'>Sea &amp; </span><SPAN DATA-ENTITY-ID="ada"><span>A</span><em>da</em></SPAN> left.</p>""";
        var text = new HtmlSearchText(html);
        Assert.Equal("Sea & Ada left.\n", text.Text);
        Assert.False(text.OverlapsEntityMention(0, 6));
        Assert.True(text.OverlapsEntityMention(5, 2));
        Assert.True(text.OverlapsEntityMention(8, 2));
        Assert.False(text.OverlapsEntityMention(9, 6));
    }

    private sealed class LegacyResolver : IStoredPathResolver
    {
        public string? Resolve(string storedPath) => storedPath;
    }

    [Fact]
    public void StoredPathResolversWithoutGrantsNeedNoReleaseImplementation()
    {
        IStoredPathResolver resolver = new LegacyResolver();
        var path = resolver.Resolve("project");
        resolver.Release(path!);
        Assert.Equal("project", path);
    }
}
