using System.Text.Json;
using Novalist.Backend;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Utilities;
using Novalist.Sdk.Models;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed class WorldSuggestionsTests : IDisposable
{
    private const string Html = "<p>The <em>harbour</em> closed.</p><p>Rae saw the ropes.</p>";
    private readonly TempDir _temp = new();
    private readonly Workspace _workspace;
    private readonly TimelineRpc _timeline;
    private readonly CharacterData _rae = new() { Name = "Rae" };
    private readonly SceneAnalysisStore _store;

    public WorldSuggestionsTests()
    {
        _workspace = new Workspace(_temp.Combine("settings"));
        _timeline = new TimelineRpc(_workspace);
        _store = new SceneAnalysisStore(_workspace.Projects, _workspace.FileService);
    }

    public void Dispose()
    {
        _workspace.Dispose();
        _temp.Dispose();
    }

    private async Task<(SceneData Scene, string Path, string Revision)> Seed()
    {
        var projects = _workspace.Projects;
        await projects.CreateProjectAsync(_temp.Path, "Test", "Book");
        await _workspace.OpenProjectAsync(projects.ProjectRoot!);
        await new EntityService(projects).SaveCharacterAsync(_rae);
        var chapter = await projects.CreateChapterAsync("Port");
        var scene = await projects.CreateSceneAsync(chapter.Guid, "Arrival");
        await projects.WriteSceneContentAsync(chapter, scene, Html);
        return (scene, projects.GetSceneFilePath(chapter, scene), (await _timeline.WorldHistoryAsync()).Revision);
    }

    private SceneAnalysisRecord Record(string sceneId) => new()
    {
        SceneId = sceneId,
        Characters = [
            new() { CharacterId = _rae.Id, Name = "Old name", Presence = ScenePresence.Present,
                Learned = [" The port is closed. ", "The port is closed.", " ", new string('x', 501)],
                Observed = ["The ropes."], Uncertain = ["Why?"], Said = ["A lie."] },
            new() { CharacterId = "missing", Name = _rae.Name, Presence = ScenePresence.Present, Learned = ["Deleted."] },
            new() { Name = _rae.Name, Presence = ScenePresence.Present, Learned = ["Unresolved."] },
            new() { CharacterId = _rae.Id, Presence = ScenePresence.Mentioned, Learned = ["Hearsay."] },
            new() { CharacterId = _rae.Id, Presence = ScenePresence.Absent, Observed = ["Impossible."] }
        ]
    };

    private string Cache(string id) => Path.Combine(_workspace.Projects.ProjectRoot!, ".novalist", "analysis", id + ".json");

    [Theory]
    [InlineData("html")]
    [InlineData("plain")]
    [InlineData("trimmed")]
    public async Task OnlyCurrentPresentCharactersSupplyReadOnlySuggestions(string source)
    {
        var (scene, path, revision) = await Seed();
        var stripped = TextDiff.StripBlockHtml(Html);
        await _store.WriteAsync(Record(scene.Id), source == "html" ? Html : source == "plain" ? stripped : stripped.Trim());
        var original = await File.ReadAllTextAsync(path);
        var cache = await File.ReadAllTextAsync(Cache(scene.Id));

        var suggestions = await _timeline.WorldSuggestionsAsync(revision, scene.Id);

        Assert.Equal([new WorldSuggestionDto(_rae.Id, "The port is closed.", false),
            new WorldSuggestionDto(_rae.Id, "The ropes.", true)], suggestions);
        Assert.Empty((await _timeline.WorldHistoryAsync()).Facts);
        Assert.False(File.Exists(Path.Combine(_workspace.Projects.ActiveDraftRoot!, "WorldHistory.json")));
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.Equal(cache, await File.ReadAllTextAsync(Cache(scene.Id)));
    }

    [Fact]
    public async Task MissingStaleOrMismatchedAnalysisDoesNotSuggestAnything()
    {
        var (scene, path, revision) = await Seed();
        var id = scene.Id;
        Assert.Empty(await _timeline.WorldSuggestionsAsync(revision, id));
        Assert.Empty(await _timeline.WorldSuggestionsAsync(revision, "../other"));
        Assert.Empty(await _timeline.WorldSuggestionsAsync(revision, "unknown"));
        await _store.WriteAsync(Record(id), "Outdated");
        Assert.Empty(await _timeline.WorldSuggestionsAsync(revision, id));
        var record = Record(id);
        await _store.WriteAsync(record, Html);
        Assert.Empty(await _timeline.WorldSuggestionsAsync("stale", id));
        record.SchemaVersion++;
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await File.WriteAllTextAsync(Cache(id), JsonSerializer.Serialize(record, options));
        Assert.Empty(await _timeline.WorldSuggestionsAsync(revision, id));
        record.SchemaVersion--;
        record.SceneId = "other";
        await File.WriteAllTextAsync(Cache(id), JsonSerializer.Serialize(record, options));
        Assert.Empty(await _timeline.WorldSuggestionsAsync(revision, id));
        await File.WriteAllTextAsync(Cache(id), "{");
        Assert.Empty(await _timeline.WorldSuggestionsAsync(revision, id));
        await _store.WriteAsync(Record(id), Html);
        await File.WriteAllTextAsync(path, FileFrontMatter.Build(id) + "<p>Edited</p>");
        Assert.Empty(await _timeline.WorldSuggestionsAsync(revision, id));
        var manifest = Path.Combine(_workspace.Projects.ActiveDraftRoot!, "scenes.json");
        var original = await File.ReadAllTextAsync(manifest);
        var replaced = FileFrontMatter.Build("different") + Html;
        await File.WriteAllTextAsync(path, replaced);
        Assert.Empty(await _timeline.WorldSuggestionsAsync(revision, id));
        Assert.Equal(replaced, await File.ReadAllTextAsync(path));
        Assert.Equal(original, await File.ReadAllTextAsync(manifest));
        File.Delete(path);
        Assert.Empty(await _timeline.WorldSuggestionsAsync(revision, id));
    }

    [Fact]
    public async Task AmbiguousIdentityOrARevisionFromAnotherDraftIsNotReused()
    {
        var (scene, _, revision) = await Seed();
        await _store.WriteAsync(Record(scene.Id), Html);
        var projects = _workspace.Projects;
        var copy = await projects.CreateDraftAsync("Copy", projects.ActiveBook!.ActiveDraftId);
        await projects.SwitchDraftAsync(copy.Id);
        Assert.Empty(await _timeline.WorldSuggestionsAsync(revision, scene.Id));
        var cloned = await _timeline.WorldHistoryAsync();
        Assert.NotEmpty(await _timeline.WorldSuggestionsAsync(cloned.Revision, scene.Id));
        var scenes = projects.ScenesManifest!.Chapters[cloned.Scenes[0].ChapterGuid];
        var archived = new SceneData { Id = scene.Id, ArchivedAt = DateTime.UtcNow };
        scenes.Add(archived);
        Assert.Empty(await _timeline.WorldSuggestionsAsync(cloned.Revision, scene.Id));
        scenes.Remove(archived);
        await new EntityService(projects).SaveLocationAsync(new LocationData { Name = "Duplicate", Id = _rae.Id });
        Assert.Empty(await _timeline.WorldSuggestionsAsync(cloned.Revision, scene.Id));
        scenes.Add(scene);
        var duplicate = await _timeline.WorldHistoryAsync();
        Assert.Empty(await _timeline.WorldSuggestionsAsync(duplicate.Revision, scene.Id));
    }
}
