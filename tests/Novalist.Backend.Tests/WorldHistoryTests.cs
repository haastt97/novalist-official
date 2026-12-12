using Novalist.Backend;
using Novalist.Backend.Rpc;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed class WorldHistoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nl-history-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _workspace;
    private readonly TimelineRpc _timeline;
    private readonly LocationData _port = new() { Name = "Harbour" };
    private readonly CharacterData _rae = new() { Name = "Rae" };

    public WorldHistoryTests()
    {
        _workspace = new Workspace(Path.Combine(_root, "settings"));
        _timeline = new TimelineRpc(_workspace);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private async Task<WorldFactDto> Seed()
    {
        var projects = _workspace.Projects;
        await projects.CreateProjectAsync(_root, "Test", "Book");
        await _workspace.OpenProjectAsync(projects.ProjectRoot!);
        var entities = new EntityService(projects);
        await entities.SaveLocationAsync(_port);
        await entities.SaveCharacterAsync(_rae);
        await entities.SaveCustomEntityTypeAsync(new() { TypeKey = "guild", DisplayName = "Guild" });
        await entities.SaveCustomEntityAsync(new() { EntityTypeKey = "guild", Name = "Pilots" });
        var chapter = await projects.CreateChapterAsync("Travel");
        var closes = await projects.CreateSceneAsync(chapter.Guid, "Closure", "2040-05-12");
        var learns = await projects.CreateSceneAsync(chapter.Guid, "News");
        learns.RelativeTime = new() { Amount = 2, Unit = StoryTimeUnit.Days };
        var earlier = await projects.CreateSceneAsync(chapter.Guid, "Memory", "2040-05-10");
        earlier.NarrativeMode = "flashback";
        await projects.SaveScenesAsync();
        return new("", _port.Id, "Access", "Open", "Closed", closes.Id, learns.Id,
            [new(_rae.Id, learns.Id)], true);
    }

    private string FilePath => Path.Combine(_workspace.Projects.ActiveDraftRoot!, "WorldHistory.json");

    [Fact]
    public async Task AnchorsSurviveRenameReopenAndDraftCloneWithoutChangingTheManuscript()
    {
        var fact = await Seed();
        var before = await _timeline.WorldHistoryAsync();
        Assert.Contains(before.Entities, e => e.Type == "guild" && e.Name == "Pilots");
        Assert.False(File.Exists(FilePath));
        Assert.Equal("2040-05-14", before.Scenes[1].Date);
        Assert.True(before.Scenes[2].Day < before.Scenes[0].Day);
        var manifest = Path.Combine(_workspace.Projects.ActiveDraftRoot!, "scenes.json");
        var original = await File.ReadAllTextAsync(manifest);
        fact = fact with { Layers = [new("coast", "summer", "winter")] };
        var created = await _timeline.ChangeWorldFactAsync(before.Revision, fact);
        var saved = Assert.Single(created.Facts);
        Assert.NotEmpty(saved.Id);
        Assert.Equal(_rae.Id, Assert.Single(saved.Learners).CharacterId);
        Assert.Equal(original, await File.ReadAllTextAsync(manifest));
        var projects = _workspace.Projects;
        await projects.RenameSceneAsync(before.Scenes[0].ChapterGuid, fact.EventSceneId, "Quarantine");
        await _workspace.OpenProjectAsync(projects.ProjectRoot!);
        var reopened = await _timeline.WorldHistoryAsync();
        Assert.Equal(fact.EventSceneId, Assert.Single(reopened.Facts).EventSceneId);
        Assert.Equal(fact.Layers, reopened.Facts[0].Layers);
        Assert.Equal("Quarantine", reopened.Scenes[0].Title);
        var source = projects.ActiveBook!.ActiveDraftId;
        var copy = await projects.CreateDraftAsync("Copy", source);
        await projects.SwitchDraftAsync(copy.Id);
        var clone = await _timeline.WorldHistoryAsync();
        Assert.Equal(saved.Id, Assert.Single(clone.Facts).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _timeline.ChangeWorldFactAsync(reopened.Revision, saved, true));
        var edited = await _timeline.ChangeWorldFactAsync(clone.Revision, saved with { Confirmed = false });
        Assert.False(Assert.Single(edited.Facts).Confirmed);
        Assert.Empty((await _timeline.ChangeWorldFactAsync(edited.Revision, saved, true)).Facts);
        await projects.SwitchDraftAsync(source);
        Assert.True(Assert.Single((await _timeline.WorldHistoryAsync()).Facts).Confirmed);
    }

    [Fact]
    public async Task RejectsStaleEditsMissingReferencesInvalidLearnersAndUnsupportedFiles()
    {
        var fact = await Seed();
        var revision = (await _timeline.WorldHistoryAsync()).Revision;
        foreach (var invalid in new[]
        {
            fact with { Property = " " }, fact with { EventSceneId = "missing" },
            fact with { RevealSceneId = "missing" }, fact with { EntityId = "missing" },
            fact with { Learners = [new(_port.Id, fact.EventSceneId)] },
            fact with { Learners = [fact.Learners[0], fact.Learners[0]] },
            fact with { Layers = [new("coast", "port", "port")] },
            fact with { Layers = [new("coast", "port", null), new("coast", null, "other")] },
            fact with { Id = "missing" }
        })
            await Assert.ThrowsAsync<InvalidOperationException>(() => _timeline.ChangeWorldFactAsync(revision, invalid));
        Assert.False(File.Exists(FilePath));
        var first = await _timeline.ChangeWorldFactAsync(revision, fact);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _timeline.ChangeWorldFactAsync(revision, fact));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _timeline.ChangeWorldFactAsync(first.Revision, fact));
        var stillThere = await _timeline.WorldHistoryAsync();
        Assert.Single(stillThere.Facts);
        await new EntityService(_workspace.Projects).SaveLocationAsync(new() { Id = _port.Id, Name = "Harbour", Locked = true });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _timeline.ChangeWorldFactAsync(stillThere.Revision, stillThere.Facts[0], true));
        const string future = """{"version":2,"facts":[]}""";
        await File.WriteAllTextAsync(FilePath, future);
        await Assert.ThrowsAsync<InvalidDataException>(() => _timeline.WorldHistoryAsync());
        Assert.Equal(future, await File.ReadAllTextAsync(FilePath));
    }
}
