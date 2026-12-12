using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class SceneMoveReviewTests
{
    [Fact]
    public async Task PreviewShowsOnlyLinksThatReverseOrderIncludingBacklinks()
    {
        using var directory = new TempDir();
        var projects = new ProjectService(new InMemoryFileService());
        await projects.CreateProjectAsync(directory.Path, "Project", "Book");
        var chapter = await projects.CreateChapterAsync("Voyage");
        var first = await projects.CreateSceneAsync(chapter.Guid, "Arrival");
        var clue = await projects.CreateSceneAsync(chapter.Guid, "Clue");
        var crossing = await projects.CreateSceneAsync(chapter.Guid, "Crossing");
        var answer = await projects.CreateSceneAsync(chapter.Guid, "Answer");
        clue.Links = [new() { TargetId = answer.Id, Note = "Sets up the answer" }];
        answer.Links = [
            new() { TargetId = crossing.Id, Note = "Explains crossing" },
            new() { TargetId = first.Id },
            new() { TargetId = "missing" },
            new() { Kind = LinkKinds.Research, TargetId = clue.Id }
        ];
        await projects.SaveScenesAsync();
        var book = projects.ActiveBook!;
        var preview = await new ManuscriptStructureService(projects).PreviewMoveAsync(book.Id, book.ActiveDraftId,
            new([answer.Id], chapter.Guid, clue.Id));
        Assert.Equal(2, preview.Changes.Length);
        var incoming = Assert.Single(preview.Changes, row => row.SceneId == clue.Id);
        Assert.Equal(("linkOrder", "changed", "before", "after", answer.Id, "Sets up the answer"),
            (incoming.Rule, incoming.Status, incoming.Before, incoming.After, incoming.NextSource, incoming.Subject));
        var outgoing = Assert.Single(preview.Changes, row => row.SceneId == answer.Id);
        Assert.Equal(("after", "before", crossing.Id), (outgoing.Before, outgoing.After, outgoing.NextSource));
        Assert.Equal(new[] { clue.Id, crossing.Id, answer.Id }, preview.Evidence.Select(row => row.SceneId));
    }

    [Fact]
    public async Task ResolvingOneDepartureKeepsTheOtherWithTheSameNameAndHonoursChapterScopes()
    {
        using var directory = new TempDir();
        var projects = new ProjectService(new InMemoryFileService());
        await projects.CreateProjectAsync(directory.Path, "Project", "Book");
        var chapter = await projects.CreateChapterAsync("Voyage");
        await projects.CreateSceneAsync(chapter.Guid, "Opening");
        var leave = await projects.CreateSceneAsync(chapter.Guid, "Leave");
        var back = await projects.CreateSceneAsync(chapter.Guid, "Return");
        var entities = new EntityService(projects);
        await entities.SaveCustomEntityTypeAsync(new() { TypeKey = "guild", FolderName = "Guilds" });
        foreach (var sceneId in new string?[] { null, leave.Id })
        {
            var character = new CharacterData { Name = "Mira" };
            character.StateOverrides.Add(new() { Chapter = chapter.Guid, Scene = sceneId, Gone = true });
            await entities.SaveCharacterAsync(character);
            (back.Cast ??= []).Add(character.Id);
        }
        await projects.SaveScenesAsync();
        var book = projects.ActiveBook!;
        var preview = await new ManuscriptStructureService(projects).PreviewMoveAsync(book.Id, book.ActiveDraftId,
            new([back.Id], chapter.Guid, leave.Id));
        var warning = Assert.Single(preview.Changes);
        Assert.Equal("resolved", warning.Status);
        Assert.Equal(leave.Id, warning.PreviousSource);
        Assert.Equal("Mira", warning.Subject);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public async Task OnlyChangesAreShownAndUndoRestoresTheOriginalReport(int extraScenes)
    {
        using var directory = new TempDir();
        var files = new InMemoryFileService();
        var projects = new ProjectService(files);
        await projects.CreateProjectAsync(directory.Path, "Project", "Book");
        var chapter = await projects.CreateChapterAsync("Voyage");
        var first = await projects.CreateSceneAsync(chapter.Guid, "May 6");
        var clue = await projects.CreateSceneAsync(chapter.Guid, "The sealed letter");
        var crossing = await projects.CreateSceneAsync(chapter.Guid, "The crossing");
        var last = await projects.CreateSceneAsync(chapter.Guid, "Port");
        first.Date = "2030-05-06";
        clue.Date = "2030-05-10";
        crossing.RelativeTime = new RelativeStoryTime { Amount = 2, Unit = StoryTimeUnit.Days };
        last.Cast = [.. Enumerable.Range(0, 10).Select(i => $"missing-{i}")];
        await projects.WriteSceneContentAsync(chapter, clue, "<p>Read the clue.</p>");
        var book = projects.ActiveBook!;
        for (var i = 0; i < extraScenes; i++)
            projects.ScenesManifest!.Chapters[chapter.Guid].Add(new SceneData
            {
                ChapterGuid = chapter.Guid, Order = i + 10, FileName = $"extra-{i}.html", Title = $"Scene {i}"
            });
        await projects.SaveScenesAsync();
        var promises = new PromiseService(projects);
        await promises.SaveAsync(clue.Id, null, "Lost letter", crossing.Id);
        await new MapService(projects, files).CreateMapAsync("Harbour");
        await projects.CreateDraftAsync("Earlier", book.ActiveDraftId);
        var snapshot = files.Files.OrderBy(pair => pair.Key).ToArray();
        var structure = new ManuscriptStructureService(projects);
        var move = new MoveScenesCommand([crossing.Id], chapter.Guid, clue.Id);
        Task<SceneMovePreview> Preview(MoveScenesCommand command) =>
            structure.PreviewMoveAsync(book.Id, book.ActiveDraftId, command);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Preview(move with { SceneIds = [first.Id, clue.Id] }));
        Assert.Equal(10, (await ManuscriptContinuity.AnalyseAsync(projects)).Findings.Count);
        var proposed = await Preview(move);
        Assert.Equal(snapshot, files.Files.OrderBy(pair => pair.Key).ToArray());
        Assert.Equal(2, proposed.Changes.Length);
        var date = Assert.Single(proposed.Changes, row => row.Rule == "date");
        Assert.Contains("12", date.Before);
        Assert.Contains("08", date.After);
        Assert.Equal(clue.Id, date.PreviousSource);
        Assert.Equal(first.Id, date.NextSource);
        var warning = Assert.Single(proposed.Changes, row => row.Rule == "payoff");
        Assert.Equal("added", warning.Status);
        Assert.Equal(crossing.Id, warning.NextSource);
        Assert.Contains("Read the clue.", Assert.Single(proposed.Evidence, e => e.SceneId == clue.Id).Text);
        Assert.Equal(PromiseState.Kept, Assert.Single(promises.Report()).State);

        Task<StructureCommit> Apply(string token) => structure.ExecuteAsync(new("reviewed", 0, book.Id, book.ActiveDraftId,
            move with { PreviewToken = token }));
        var path = projects.GetSceneFilePath(chapter, clue);
        await files.WriteTextAsync(path, FileFrontMatter.Stamp("Changed externally", "foreign-id"));
        var external = files.Files.OrderBy(pair => pair.Key).ToArray();
        await Assert.ThrowsAsync<IOException>(() => Apply(proposed.Token));
        Assert.Equal(external, files.Files.OrderBy(pair => pair.Key).ToArray());
        await projects.WriteSceneContentAsync(chapter, clue, "<p>Changed.</p>");
        Assert.Equal("stale-move-preview", (await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(proposed.Token))).Message);
        var revised = await Preview(move);
        var committed = await Apply(revised.Token);
        Assert.Equal(PromiseState.OutOfOrder, Assert.Single(promises.Report()).State);
        var reverse = await Preview(move with { BeforeSceneId = last.Id });
        Assert.Equal("resolved", Assert.Single(reverse.Changes, r => r.Rule == "payoff").Status);
        await structure.RestoreAsync(committed.OperationId, true);
        Assert.Equal(PromiseState.Kept, Assert.Single(promises.Report()).State);
        Assert.Equal(revised.Token, (await Preview(move)).Token);
    }
}
