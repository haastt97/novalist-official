using System.Net;
using System.Text;
using NSubstitute;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Novalist.Core.Utilities;
using Xunit;

namespace Novalist.Core.Tests.Services;

[Collection(LexiconStaticsCollection.Name)]
public sealed class MapsStyleDialogueWave8Tests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static ProseStyleFinding Find(ProseStyleReport report, string key) =>
        report.Findings.Single(f => f.Key == key);

    [Fact]
    public async Task EntityService_GetProjectImagesAsync_NormalizesWorldBibleSlashes()
    {
        var bookRoot = Path.Combine(_dir.Path, "Books", "Book1");
        var wbRoot = Path.Combine(_dir.Path, "World Bible");
        var bookImgDir = Path.Combine(bookRoot, "Images");
        var wbImgDir = Path.Combine(wbRoot, "Images", "Maps");
        Directory.CreateDirectory(bookImgDir);
        Directory.CreateDirectory(wbImgDir);
        await File.WriteAllBytesAsync(Path.Combine(bookImgDir, "local.png"), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(wbImgDir, "realm.png"), [4, 5, 6]);

        var meta = new ProjectMetadata();
        var book = new BookData();
        var project = Substitute.For<IProjectService>();
        project.ProjectRoot.Returns(_dir.Path);
        project.ActiveBookRoot.Returns(bookRoot);
        project.WorldBibleRoot.Returns(wbRoot);
        project.ActiveBook.Returns(book);
        project.CurrentProject.Returns(meta);

        var sut = new EntityService(project);
        var images = await sut.GetProjectImagesAsync();

        Assert.Contains("Images/local.png", images);
        Assert.Contains("World Bible/Images/Maps/realm.png", images);
        Assert.All(images, path => Assert.DoesNotContain('\\', path));
        Assert.Equal("World Bible/Images/Maps/realm.png",
            sut.ResolveProjectRelativeImage("World Bible/Images/Maps/realm.png"));
    }

    [Fact]
    public void ProseStyle_DialogueOnly_ReportsWeakVerbsAndPassiveVoice()
    {
        const string text = "\"You are going to get yourself killed, Kay. Mark was mixed up in a lot.\"";

        var dialogueOnly = ProseStyleAnalyzer.Analyze(text, "en", scope: ProseScope.DialogueOnly);
        var weak = Find(dialogueOnly, "weakVerbs");
        var passive = Find(dialogueOnly, "passiveVoice");

        Assert.True(weak.Count > 0);
        Assert.Contains(weak.Examples, e => e.Text.Equals("get", StringComparison.OrdinalIgnoreCase));
        Assert.True(passive.Count > 0);
        Assert.Contains(passive.Examples, e => e.Text.Contains("was mixed", StringComparison.OrdinalIgnoreCase));

        // Everything scope still skips weak verbs and passive voice inside dialogue.
        var everything = ProseStyleAnalyzer.Analyze(text, "en", scope: ProseScope.Everything);
        Assert.Equal(0, Find(everything, "weakVerbs").Count);
        Assert.Equal(0, Find(everything, "passiveVoice").Count);
    }

    [Fact]
    public void ProseStyle_WatchWords_MatchCapitalizedAndGermanNouns()
    {
        const string text = "Suddenly the storm broke. Das Haus stand am See und plötzlich kam Ärger.";

        var report = ProseStyleAnalyzer.Analyze(
            text,
            "de",
            watchWords: ["Suddenly", "Haus", "Ärger", "suddenly", "  "]);

        var watch = Find(report, "watchWords");
        Assert.True(watch.Supported);
        Assert.Equal(3, watch.Count);
        Assert.Contains(watch.Examples, e => e.Text == "Suddenly");
        Assert.Contains(watch.Examples, e => e.Text == "Haus");
        Assert.Contains(watch.Examples, e => e.Text == "Ärger");
    }

    [Fact]
    public void DialogueScanner_ContextBounds_StopsAtCjkCornerBrackets()
    {
        const string html = "<p>「おはよう」とアリスは言った。「元気？」とボブが答えた。『本当？』とキャロルが聞いた。</p>";

        var spans = DialogueScanner.Scan(html);

        Assert.Equal(3, spans.Count);
        Assert.Equal("おはよう", spans[0].Text);
        Assert.Equal("とアリスは言った。", spans[0].ContextAfter);
        Assert.DoesNotContain("元気", spans[0].ContextAfter);

        Assert.Equal("元気？", spans[1].Text);
        Assert.Equal("とアリスは言った。", spans[1].ContextBefore);
        Assert.Equal("とボブが答えた。", spans[1].ContextAfter);
        Assert.DoesNotContain("おはよう", spans[1].ContextBefore);
        Assert.DoesNotContain("本当", spans[1].ContextAfter);

        Assert.Equal("本当？", spans[2].Text);
        Assert.Equal("とボブが答えた。", spans[2].ContextBefore);
        Assert.Equal("とキャロルが聞いた。", spans[2].ContextAfter);
    }

    [Fact]
    public async Task ExtensionGalleryService_CheckForUpdates_SkipsNetworkWhenExtensionsDirMissing()
    {
        var requests = 0;
        var missingDir = Path.Combine(_dir.Path, "missing-extensions");
        using var http = new HttpClient(new CountingHandler(() =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
        }));

        var sut = new ExtensionGalleryService(http, missingDir, Path.Combine(_dir.Path, "dl"));
        var updates = await sut.CheckForUpdatesAsync();

        Assert.Empty(updates);
        Assert.Equal(0, requests);
    }

    private sealed class CountingHandler(Func<HttpResponseMessage> factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(factory());
    }
}
