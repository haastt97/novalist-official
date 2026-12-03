using System.Text.Json;
using Novalist.Backend.Rpc;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Backend.Tests;

/// <summary>
/// The graph and the write-back read a row's target the same way, and the
/// inverse box is filled from the entry the row names rather than from anything
/// stored on this one.
/// </summary>
public sealed class RelationshipNamesTests : IDisposable
{
    private readonly string _root;
    private readonly Workspace _workspace;
    private readonly EntitiesRpc _rpc;

    public RelationshipNamesTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nl-relnames-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _workspace = new Workspace(Path.Combine(_root, "settings"));
        _workspace.Projects.CreateProjectAsync(_root, "Names", "Book").GetAwaiter().GetResult();
        _workspace.OpenProjectAsync(_workspace.Projects.ProjectRoot!).GetAwaiter().GetResult();
        _rpc = new EntitiesRpc(_workspace);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private EntityService Entities => new(_workspace.Projects);
    private RelationshipsRpc Graph => new(_workspace);

    private async Task<string> PersonAsync(string name, string surname = "", params string[] aliases)
    {
        var person = new CharacterData { Name = name, Surname = surname, Aliases = [.. aliases] };
        await Entities.SaveCharacterAsync(person);
        return person.Id;
    }

    private async Task<string[]> RowsAsync(string id, string type = "character")
        => [.. (await _rpc.GetAsync(type, id)).GetProperty("relationships").EnumerateArray()
            .Select(r => $"{r.GetProperty("role").GetString()} -> {r.GetProperty("target").GetString()}")];

    private Task<string[]> BoxesAsync(string id) => _rpc.RelationshipInversesAsync("character", id);

    private string FileOf(string id)
        => Directory.GetFiles(_workspace.Projects.ProjectRoot!, id + ".json", SearchOption.AllDirectories).Single();

    // ── One reading of a target, for the graph and the write-back alike ──

    [Theory]
    [InlineData("Liam Cole", "liam")]                 // the whole name
    [InlineData("liam", "liam")]                      // a first name only one character has
    [InlineData("The Fox", "")]                       // an alias: neither follows one
    [InlineData("Liam, The Foundry", "liam,foundry")] // a list, across kinds
    [InlineData("Amy", "")]                           // a first name two characters share
    [InlineData("Rose", "")]                          // a name a person and an item share
    [InlineData("The Foundry", "foundry")]            // an entry of another kind
    [InlineData("Mira, the Brave", "brave")]          // a name with a comma of its own
    [InlineData("Mara, Liam", "liam")]                // the entry itself is not its own target
    [InlineData("Nobody at all", "")]
    public async Task TheGraphDrawsToExactlyTheEntriesTheWriteBackWritesOn(string target, string expected)
    {
        var mara = await PersonAsync("Mara");
        var named = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["liam"] = await PersonAsync("Liam", "Cole", "The Fox"),
            ["amy1"] = await PersonAsync("Amy", "Reed"),
            ["amy2"] = await PersonAsync("Amy", "Stone"),
            ["rose"] = await PersonAsync("Rose"),
            ["brave"] = await PersonAsync("Mira, the Brave")
        };
        var ship = new ItemData { Name = "Rose" };
        await Entities.SaveItemAsync(ship);
        named["ship"] = ship.Id;
        var foundry = new LocationData { Name = "The Foundry" };
        await Entities.SaveLocationAsync(foundry);
        named["foundry"] = foundry.Id;

        await _rpc.SetRelationshipsAsync(mara, [new RelationshipEditRowDto("knows", target, "known by")]);

        var graph = await Graph.GetGraphAsync();
        var drawn = graph.Single(n => n.Id == mara).Relationships.Single().TargetIds;
        var written = graph.Where(n => n.Relationships.Any(r => r.Role == "known by")).Select(n => n.Id);
        string[] wanted = [.. expected.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(key => named[key])];

        Assert.Equal(wanted.Order(), drawn.Order());
        Assert.Equal(wanted.Order(), written.Order());
    }

    [Fact]
    public async Task TheNeighbourhoodFollowsTheSameEdgesTheCanvasDraws()
    {
        // Named by first name, and as one of a list: both are lines on the
        // canvas, and both used to be dead ends for the walk around a root.
        var mara = await PersonAsync("Mara");
        var liam = await PersonAsync("Liam", "Cole");
        var amy = await PersonAsync("Amy");
        await PersonAsync("Stranger");
        await _rpc.SetRelationshipsAsync(mara, [new RelationshipEditRowDto("knows", "Liam, Amy", null)]);

        var near = await Graph.GetGraphAsync(mara, depth: 1);

        Assert.Equal(new[] { mara, liam, amy }.Order(), near.Select(n => n.Id).Order());
    }

    [Fact]
    public async Task ASceneIsEdgedToItsCastById()
    {
        var first = await PersonAsync("Twin");
        var second = await PersonAsync("Twin");
        var chapter = await _workspace.Projects.CreateChapterAsync("One");
        var scene = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Both of them");
        scene.Cast = [first, second];
        await _workspace.Projects.SaveScenesAsync();

        var node = (await Graph.GetGraphAsync(includeScenes: true)).Single(n => n.EntityType == "scene");

        // Two entries with one name are both in the scene; by name they were one.
        Assert.Equal(new[] { first, second }.Order(), node.Relationships.SelectMany(r => r.TargetIds).Order());
    }

    // ── What the inverse box shows, and what an edit to it does ──

    [Fact]
    public async Task TheBoxIsFilledFromTheTargetsRowAndIsInNothingThatIsSaved()
    {
        var mara = await PersonAsync("Mara");
        var liam = await PersonAsync("Liam");
        await _rpc.SetRelationshipsAsync(mara, [new RelationshipEditRowDto("Mother", "Liam", "Son")]);

        Assert.Equal(["Son"], await BoxesAsync(mara));
        Assert.Equal(["Mother"], await BoxesAsync(liam));

        // It is asked for on its own and is in nothing else: not the entry as
        // it is read, not the reply to writing it, not the file.
        var read = await _rpc.GetAsync("character", mara);
        var reply = await _rpc.SetRelationshipsAsync(mara, [new RelationshipEditRowDto("Mother", "Liam", "Son", null, "Son")]);
        Assert.False(read.GetProperty("relationships")[0].TryGetProperty("inverseRole", out _));
        Assert.False(reply.GetProperty("relationships")[0].TryGetProperty("inverseRole", out _));
        Assert.DoesNotContain("inverseRole", await File.ReadAllTextAsync(FileOf(mara), TestContext.Current.CancellationToken));
        Assert.DoesNotContain("Son", await File.ReadAllTextAsync(FileOf(mara), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnEntryWithNoRowsHasNoBoxesAndAnyKindOfEntryCanBeAsked()
    {
        var mara = await PersonAsync("Mara");
        var foundry = new LocationData { Name = "The Foundry" };
        await Entities.SaveLocationAsync(foundry);
        await _rpc.SetRelationshipsAsync(mara, [new RelationshipEditRowDto("born in", "The Foundry", "birthplace of")]);

        Assert.Empty(await BoxesAsync(await PersonAsync("Alone")));
        Assert.Equal(["born in"], await _rpc.RelationshipInversesAsync("location", foundry.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _rpc.RelationshipInversesAsync("character", "missing"));
    }

    [Fact]
    public async Task SavingAnEntryAsItWasReadChangesNoFileAndRecordsNoRevision()
    {
        var mara = await PersonAsync("Mara", "Vance");
        var liam = await PersonAsync("Liam");
        await _rpc.SetRelationshipsAsync(mara, [new RelationshipEditRowDto("Mother", "Liam", "Son")]);
        var before = (await File.ReadAllBytesAsync(FileOf(mara), TestContext.Current.CancellationToken),
            await File.ReadAllBytesAsync(FileOf(liam), TestContext.Current.CancellationToken));
        var revisions = (_rpc.History(mara).Length, _rpc.History(liam).Length);
        var pairs = JsonSerializer.Serialize(_workspace.Settings.Settings.RelationshipPairs);

        // Exactly what the Codex sends for a row nobody touched: what the box
        // shows, and that this is also what it showed when it was read.
        var shown = (await BoxesAsync(mara)).Single();
        await _rpc.SetRelationshipsAsync(mara, [new RelationshipEditRowDto("Mother", "Liam", shown, "", shown)]);

        Assert.Equal(before.Item1, await File.ReadAllBytesAsync(FileOf(mara), TestContext.Current.CancellationToken));
        Assert.Equal(before.Item2, await File.ReadAllBytesAsync(FileOf(liam), TestContext.Current.CancellationToken));
        Assert.Equal(revisions, (_rpc.History(mara).Length, _rpc.History(liam).Length));
        Assert.Equal(pairs, JsonSerializer.Serialize(_workspace.Settings.Settings.RelationshipPairs));
    }

    [Fact]
    public async Task EditingTheBoxChangesTheTargetsRowInsteadOfAddingOne()
    {
        var mara = await PersonAsync("Mara");
        var liam = await PersonAsync("Liam");
        await _rpc.SetRelationshipsAsync(mara,
        [
            new RelationshipEditRowDto("Mother", "Liam", "Son"),
            new RelationshipEditRowDto("Teacher", "Liam", "Student")
        ]);

        await _rpc.SetRelationshipsAsync(mara,
        [
            new RelationshipEditRowDto("Mother", "Liam", "Son", null, "Son"),
            new RelationshipEditRowDto("Teacher", "Liam", "Apprentice", null, "Student")
        ]);

        Assert.Equal(["Son -> Mara", "Apprentice -> Mara"], await RowsAsync(liam));
        Assert.Equal(["Son", "Apprentice"], await BoxesAsync(mara));
        Assert.Equal("Teacher", _rpc.InverseRole("Apprentice"));
    }
}
