using Novalist.Backend;
using Novalist.Backend.Rpc;
using Xunit;

namespace Novalist.Backend.Tests;

/// <summary>Time-scoped restatements from the RPC the Codex panel and the peek
/// card call.</summary>
public sealed class StateOverrideRpcTests : IDisposable
{
    private readonly string _root;
    private readonly Workspace _workspace;
    private readonly EntitiesRpc _rpc;

    public StateOverrideRpcTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nl-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _workspace = new Workspace(Path.Combine(_root, "settings"));
        _workspace.Projects.CreateProjectAsync(_root, "StateNovel", "Book").GetAwaiter().GetResult();
        _workspace.OpenProjectAsync(_workspace.Projects.ProjectRoot!).GetAwaiter().GetResult();
        _rpc = new EntitiesRpc(_workspace);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private async Task<string> LocationAsync(string name = "Aelthorn")
    {
        var created = await _rpc.CreateAsync("location", name);
        return created.GetProperty("id").GetString()!;
    }

    private static StateOverrideDto Override(
        string chapter, string? scene = null, string? description = null,
        string? name = null, string? note = null)
        => new(null, chapter, scene, name, description, null, note);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinuityAndPeekAgreeOnTheThirdSceneEvenWithLegacyTitles(bool legacy)
    {
        var projects = _workspace.Projects;
        var chapter = await projects.CreateChapterAsync("Arrival");
        var scenes = new List<Core.Models.SceneData>();
        var location = new Core.Models.LocationData { Name = "Harbour" };
        foreach (var title in new[] { "Dock", "Wait", "Leave", "Return" })
        {
            var scene = await projects.CreateSceneAsync(chapter.Guid, title);
            scene.Cast = [location.Id];
            scenes.Add(scene);
        }
        await projects.SaveScenesAsync();
        location.StateOverrides.Add(new()
        {
            Chapter = chapter.Guid, Scene = legacy ? "Leave" : scenes[2].Id, Name = "Ruins", Gone = true
        });
        await new Core.Services.EntityService(projects).SaveLocationAsync(location);

        var report = await new StyleRpc(_workspace).ContinuityAsync();
        Assert.Equal(scenes[3].Id, Assert.Single(report.Findings).SceneId);
        var peek = await _rpc.ResolveStateAsync("location", location.Id, null, chapter.Guid, chapter.Title, "Leave");
        Assert.Equal("Ruins", peek.Name);
        Assert.Equal("Ch: Arrival - Sc: Leave", peek.ScopeLabel);
    }

    [Theory]
    [InlineData("Lost")]
    [InlineData("Repeat")]
    public async Task BrokenOrAmbiguousSceneNeverBecomesAChapterOverride(string reference)
    {
        var projects = _workspace.Projects;
        var chapter = await projects.CreateChapterAsync("Arrival");
        var id = await LocationAsync();
        foreach (var title in new[] { "Start", "Repeat", "Repeat" })
        {
            var scene = await projects.CreateSceneAsync(chapter.Guid, title);
            scene.Cast = [id];
        }
        await projects.SaveScenesAsync();
        var saved = await _rpc.SetStateOverridesAsync("location", id,
            [Override(chapter.Guid, reference, name: "Ruins") with { Gone = true }]);
        Assert.Equal(reference, Assert.Single(saved).Scene);
        Assert.Empty((await new StyleRpc(_workspace).ContinuityAsync()).Findings);
        Assert.False((await _rpc.ResolveStateAsync("location", id, null, chapter.Guid, chapter.Title, "Repeat")).IsOverridden);
    }

    [Fact]
    public async Task OnlyAnExplicitWholeChapterDepartureUsesTheChapterStart()
    {
        var projects = _workspace.Projects;
        var chapter = await projects.CreateChapterAsync("Arrival");
        var first = await projects.CreateSceneAsync(chapter.Guid, "Gone");
        var later = await projects.CreateSceneAsync(chapter.Guid, "Return");
        var id = await LocationAsync();
        first.Cast = later.Cast = [id];
        await projects.SaveScenesAsync();
        await _rpc.SetStateOverridesAsync("location", id, [Override(chapter.Title) with { Gone = true }]);
        var report = await new StyleRpc(_workspace).ContinuityAsync();
        Assert.Equal(later.Id, Assert.Single(report.Findings).SceneId);
    }

    [Fact]
    public async Task SelectingTheSecondOfTwoIdenticallyNamedScenesOnlyRestatesThatScene()
    {
        var projects = _workspace.Projects;
        var chapter = await projects.CreateChapterAsync("Arrival");
        var first = await projects.CreateSceneAsync(chapter.Guid, "Return");
        var second = await projects.CreateSceneAsync(chapter.Guid, "Return");
        var id = await LocationAsync();
        await _rpc.SetStateOverridesAsync("location", id,
            [Override(chapter.Guid, second.Id, name: "Ruins")]);
        var peek = await _rpc.ResolveStateAsync("location", id, null, chapter.Guid, chapter.Title, second.Title, second.Id);
        Assert.Equal("Ruins", peek.Name);
        Assert.Equal("Ch: Arrival - Sc: Return", peek.ScopeLabel);
        Assert.False((await _rpc.ResolveStateAsync("location", id, null, chapter.Guid, chapter.Title, first.Title, first.Id)).IsOverridden);
        Assert.False((await _rpc.ResolveStateAsync("location", id, null, chapter.Guid, chapter.Title, first.Title)).IsOverridden);
    }

    [Fact]
    public async Task SavingAnUnambiguousLegacyTitleAnchorsItAcrossRenameAndMove()
    {
        var projects = _workspace.Projects;
        var chapter = await projects.CreateChapterAsync("Arrival");
        var destination = await projects.CreateChapterAsync("Departure");
        var leave = await projects.CreateSceneAsync(chapter.Guid, "Leave");
        var id = await LocationAsync();
        var saved = await _rpc.SetStateOverridesAsync("location", id,
            [Override(chapter.Title, "Leave", name: "Ruins") with { Gone = true }]);
        Assert.Equal(leave.Id, Assert.Single(saved).Scene);
        await projects.RenameSceneAsync(chapter.Guid, leave.Id, "Farewell");
        await projects.MoveScenesAsync([leave.Id], destination.Guid, 0);
        var replacement = await projects.CreateSceneAsync(chapter.Guid, "Leave");
        replacement.Cast = [id];
        var later = await projects.CreateSceneAsync(destination.Guid, "Return");
        later.Cast = [id];
        await projects.SaveScenesAsync();
        await _workspace.OpenProjectAsync(projects.ProjectRoot!);

        var peek = await _rpc.ResolveStateAsync("location", id, null, destination.Guid, destination.Title, "Farewell");
        Assert.Equal("Ruins", peek.Name);
        Assert.Equal("Ch: Departure - Sc: Farewell", peek.ScopeLabel);
        Assert.False((await _rpc.ResolveStateAsync("location", id, null, chapter.Guid, chapter.Title, "Leave")).IsOverridden);
        Assert.Equal(later.Id, Assert.Single((await new StyleRpc(_workspace).ContinuityAsync()).Findings).SceneId);
    }

    [Fact]
    public async Task ANewEntryHasNoRestatements()
    {
        Assert.Empty(await _rpc.GetStateOverridesAsync("location", await LocationAsync()));
    }

    [Fact]
    public async Task RestatementsRoundTrip()
    {
        var id = await LocationAsync();

        var saved = await _rpc.SetStateOverridesAsync(
            "location", id, [Override("ch-2", description: "Razed.", note: "The siege.")]);

        Assert.Equal("Razed.", saved.Single().Description);
        Assert.Equal("The siege.", saved.Single().Note);
    }

    [Fact]
    public async Task AnEmptyRestatementIsDropped()
    {
        // It would claim the entry differs there while saying nothing about how.
        var id = await LocationAsync();

        var saved = await _rpc.SetStateOverridesAsync(
            "location", id, [Override("ch-2", note: "just a note")]);

        Assert.Empty(saved);
    }

    [Fact]
    public async Task ResolveReturnsTheRestatementForThatChapter()
    {
        var id = await LocationAsync();
        await _rpc.SetStateOverridesAsync("location", id, [Override("ch-2", description: "Razed.")]);

        var resolved = await _rpc.ResolveStateAsync("location", id, null, "ch-2", "The Fall", null);

        Assert.True(resolved.IsOverridden);
        Assert.Equal("Razed.", resolved.Description);
        Assert.Equal("Ch: The Fall", resolved.ScopeLabel);
    }

    [Fact]
    public async Task ResolveElsewhereReadsTheEntryAsItself()
    {
        var id = await LocationAsync();
        await _rpc.SetStateOverridesAsync("location", id, [Override("ch-2", description: "Razed.")]);

        var resolved = await _rpc.ResolveStateAsync("location", id, null, "ch-1", "Before", null);

        Assert.False(resolved.IsOverridden);
    }

    [Fact]
    public async Task ResolvingAnUnknownEntryIsNotOverridden()
    {
        var resolved = await _rpc.ResolveStateAsync("location", "nope", null, "ch-1", null, null);

        Assert.False(resolved.IsOverridden);
    }

    [Fact]
    public async Task SettingOnAnUnknownEntryThrows()
    {
        await Assert.ThrowsAnyAsync<Exception>(
            () => _rpc.SetStateOverridesAsync("location", "nope", [Override("ch-1", description: "x")]));
    }

    [Fact]
    public async Task RestatementsSurviveAReload()
    {
        var id = await LocationAsync();
        await _rpc.SetStateOverridesAsync("location", id, [Override("ch-2", description: "Razed.")]);

        await _workspace.OpenProjectAsync(_workspace.Projects.ProjectRoot!);

        Assert.Single(await new EntitiesRpc(_workspace).GetStateOverridesAsync("location", id));
    }

    [Fact]
    public async Task EveryEntityTypeCanBeRestated()
    {
        foreach (var type in new[] { "item", "lore", "character" })
        {
            var created = await _rpc.CreateAsync(type, "Thing");
            var id = created.GetProperty("id").GetString()!;

            var saved = await _rpc.SetStateOverridesAsync(
                "" + type, id, [Override("ch-2", description: "Changed.")]);

            Assert.Single(saved);
        }
    }

    [Fact]
    public async Task AFieldCanBeRestated()
    {
        var id = await LocationAsync();

        var saved = await _rpc.SetStateOverridesAsync(
            "location", id,
            [new StateOverrideDto(null, "ch-2", null, null, null,
                new Dictionary<string, string> { ["Owner"] = "The thief" }, null)]);

        Assert.Equal("The thief", saved.Single().Fields!["Owner"]);
    }

    [Fact]
    public async Task ABlankFieldKeyIsDropped()
    {
        var id = await LocationAsync();

        var saved = await _rpc.SetStateOverridesAsync(
            "location", id,
            [new StateOverrideDto(null, "ch-2", null, null, "Razed.",
                new Dictionary<string, string> { ["  "] = "nothing" }, null)]);

        Assert.True(saved.Single().Fields == null || saved.Single().Fields!.Count == 0);
    }
}
