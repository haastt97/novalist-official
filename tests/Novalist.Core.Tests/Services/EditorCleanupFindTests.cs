using NSubstitute;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Utilities;
using Xunit;

namespace Novalist.Core.Tests.Services;

public class EditorCleanupFindTests
{
    [Fact]
    public void ProseCleanup_TrimParagraphs_RunsWithoutOtherBlockRules()
    {
        var options = new CleanupOptions { Rules = [CleanupRule.TrimParagraphs] };
        var html = "<p>   Leading and trailing spaces   </p><p>\tTabbed\t</p>";

        var cleaned = ProseCleanup.Apply(html, options);

        Assert.Equal("<p>Leading and trailing spaces</p><p>Tabbed</p>", cleaned);
        Assert.True(ProseCleanup.Changes(html, options));
    }

    [Fact]
    public async Task CleanupService_RunAsync_UpdatesSceneWordCount()
    {
        var project = Substitute.For<IProjectService>();
        var chapter = new ChapterData { Title = "Chapter 1", Order = 1 };
        var scene = new SceneData { Title = "Scene 1", Order = 1, ChapterGuid = chapter.Guid, WordCount = 99 };
        project.GetChaptersOrdered().Returns([chapter]);
        project.GetScenesForChapter(chapter.Guid).Returns([scene]);
        project.ReadSceneContentAsync(chapter, scene).Returns("<p>  Hello   world  </p><p><br></p>");

        var service = new CleanupService(project);
        var options = new CleanupOptions
        {
            Rules = [CleanupRule.CollapseSpaces, CleanupRule.TrimParagraphs, CleanupRule.DropEmptyParagraphs]
        };

        var report = await service.RunAsync(options);

        Assert.Equal(1, report.ScenesChanged);
        Assert.Equal(2, scene.WordCount);
        await project.Received(1).WriteSceneContentAsync(chapter, scene, "<p>Hello world</p>");
        await project.Received(1).SaveScenesAsync();
    }

    [Fact]
    public async Task FindReplaceService_CollectCodex_IncludesCustomEntityTypesAndPreservesTitleInWritingExtras()
    {
        var project = Substitute.For<IProjectService>();
        var book = new BookData { Id = "book-1", Name = "First Book" };
        var chapter = new ChapterData { Guid = "chap-1", Title = "Chapter One" };
        var scene = new SceneData { Id = "scene-1", Title = "Opening", Notes = "Order notes" };
        project.ActiveBook.Returns(book);
        project.GetChaptersOrdered().Returns([chapter]);
        project.GetScenesForChapter(chapter.Guid).Returns([scene]);
        project.ReadSceneContentAsync(chapter, scene).Returns("<p>Plain prose</p>");

        var entities = Substitute.For<IEntityService>();
        entities.LoadCharactersAsync().Returns([]);
        entities.LoadLocationsAsync().Returns([]);
        entities.LoadItemsAsync().Returns([]);
        entities.LoadLoreAsync().Returns([]);
        entities.GetCustomEntityTypes().Returns([
            new CustomEntityTypeDefinition { TypeKey = "faction", DisplayName = "Faction" }
        ]);
        entities.LoadCustomEntitiesAsync("faction").Returns([
            new CustomEntityData
            {
                EntityTypeKey = "faction",
                Name = "Silver Order",
                Sections = [new EntitySection { Title = "History", Content = "<p>Ancient Order secret</p>" }]
            }
        ]);

        var service = new FindReplaceService(project, entities);
        var options = new FindOptions { Pattern = "Order", IncludeSceneNotes = true, IncludeCodex = true };

        var legacyMatches = await service.FindAsync(options);
        var codexMatches = legacyMatches.Where(m => m.Field == "codex").ToList();
        Assert.Equal(2, codexMatches.Count);
        Assert.All(codexMatches, m => Assert.Equal("Silver Order", m.SceneTitle));

        var sceneRef = new SceneRef(book.Id, "draft-1", chapter.Guid, scene.Id);
        var resolved = new ResolvedWritingScene(sceneRef, book, chapter, scene, new ScenesManifest(), "", "");
        var writingMatches = await service.FindWritingExtrasAsync(options, [resolved]);

        var writingNotes = Assert.Single(writingMatches, m => m.Field == "notes");
        Assert.Equal(string.Empty, writingNotes.Hash);
        var writingCodex = writingMatches.Where(m => m.Field == "codex").ToList();
        Assert.Equal(2, writingCodex.Count);
        Assert.All(writingCodex, m =>
        {
            Assert.Equal("Silver Order", m.Hash);
            Assert.Equal(string.Empty, m.Ref.ChapterGuid);
        });
    }

    [Fact]
    public void HtmlSearchText_EmitsNewlinesForAllBlockClosingTagsAndEnablesWholeWordSearch()
    {
        var html = "<h1>Title</h1><h2>Sub</h2><ul><li>Alpha</li><li>Beta</li></ul><blockquote>Quote</blockquote><div>Block</div><p>End</p>";
        var searchText = new HtmlSearchText(html);

        Assert.Equal("Title\nSub\nAlpha\nBeta\nQuote\nBlock\nEnd\n", searchText.Text);

        var snapshot = new WritingSceneSnapshot(new SceneRef("b", "d", "c", "s"), html, "h1", 1);
        Assert.Single(FindReplaceService.FindWriting(new FindOptions { Pattern = "Alpha", WholeWord = true }, [snapshot]));
        Assert.Single(FindReplaceService.FindWriting(new FindOptions { Pattern = "Beta", WholeWord = true }, [snapshot]));
        Assert.Single(FindReplaceService.FindWriting(new FindOptions { Pattern = "Title", WholeWord = true }, [snapshot]));
        Assert.Empty(FindReplaceService.FindWriting(new FindOptions { Pattern = "AlphaBeta" }, [snapshot]));
    }
}
