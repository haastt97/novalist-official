using Novalist.Backend;
using Novalist.Backend.Rpc;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed class CodexWave4BackendTests : IDisposable
{
    private readonly string _root;
    private readonly Workspace _workspace;
    private readonly EntitiesRpc _rpc;
    private readonly AttachmentsRpc _attachments;
    private readonly ArcRpc _arcs;
    private readonly GroupsRpc _groups;
    private readonly WikiRpc _wiki;
    private readonly EntityService _entities;

    public CodexWave4BackendTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nl-w4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _workspace = new Workspace(Path.Combine(_root, "settings"));
        _workspace.Projects.CreateProjectAsync(_root, "Wave4Novel", "Book One").GetAwaiter().GetResult();
        _workspace.OpenProjectAsync(_workspace.Projects.ProjectRoot!).GetAwaiter().GetResult();
        _entities = new EntityService(_workspace.Projects);
        _rpc = new EntitiesRpc(_workspace);
        _attachments = new AttachmentsRpc(_workspace);
        _arcs = new ArcRpc(_workspace);
        _groups = new GroupsRpc(_workspace);
        _wiki = new WikiRpc(_workspace);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    // ── Bug 1: Locked entries refused across all mutators ───────────

    [Fact]
    public async Task LockedEntries_RefuseAllEntityMutatingRpcsAndSkipReciprocalAndGroupRewrites()
    {
        var lockedChar = new CharacterData { Name = "Settled", Group = "House" };
        var openChar = new CharacterData { Name = "Open", Group = "House" };
        var thirdChar = new CharacterData { Name = "Third" };
        var lockedPlace = new LocationData { Name = "Keep" };
        await _entities.SaveCharacterAsync(lockedChar);
        await _entities.SaveCharacterAsync(openChar);
        await _entities.SaveCharacterAsync(thirdChar);
        await _entities.SaveLocationAsync(lockedPlace);

        var file = Path.Combine(_root, "note.txt");
        await File.WriteAllTextAsync(file, "hello");
        var att = (await _attachments.AddAsync("character", lockedChar.Id, file))[0];

        await _rpc.SetLockedAsync("character", lockedChar.Id, true);
        await _rpc.SetLockedAsync("location", lockedPlace.Id, true);

        // Relationships: locked subject refused.
        var relErr = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _rpc.SetRelationshipsAsync(lockedChar.Id, [new RelationshipEditRowDto("ally", "Open", "ally")]));
        Assert.Equal(EntitiesRpc.LockedMessage, relErr.Message);

        // Relationships: unlocked subject targeting BOTH lockedChar and thirdChar skips lockedChar on disk.
        await _rpc.SetRelationshipsAsync(openChar.Id, [
            new RelationshipEditRowDto("friend", "Settled", "friend"),
            new RelationshipEditRowDto("friend", "Third", "friend")
        ]);
        Assert.Empty((await _entities.LoadCharactersAsync()).Single(c => c.Id == lockedChar.Id).Relationships);
        Assert.Single((await _entities.LoadCharactersAsync()).Single(c => c.Id == thirdChar.Id).Relationships);

        // Group, Parent, IsWorld, CustomProp, Images, Overrides, Policies, Delete.
        await AssertLocked(() => _rpc.SetGroupAsync("character", lockedChar.Id, "Other"));
        await AssertLocked(() => _rpc.SetParentAsync(lockedPlace.Id, "Realm"));
        await AssertLocked(() => _rpc.SetIsWorldAsync(lockedPlace.Id, true));
        await AssertLocked(() => _rpc.SetCustomPropAsync("character", lockedChar.Id, "Rank", "Captain"));
        await AssertLocked(() => _rpc.RemoveImageAsync("character", lockedChar.Id, "Images/x.png"));
        await AssertLocked(() => _rpc.SetOverrideAsync(lockedChar.Id, "ch1", null, new() { ["role"] = "King" }));
        await AssertLocked(() => _rpc.SetAiPolicyAsync("character", lockedChar.Id, "Never", []));
        await AssertLocked(() => _rpc.SetReaderPolicyAsync("character", lockedChar.Id, true, []));
        await AssertLocked(() => _rpc.SetStateOverridesAsync("character", lockedChar.Id, []));
        await AssertLocked(() => _rpc.SetMatchSettingsAsync("character", lockedChar.Id, true, false, [], []));
        await AssertLocked(() => _rpc.DeleteAsync("character", lockedChar.Id, false));

        // AttachmentsRpc & ArcRpc.
        await AssertLocked(() => _attachments.AddAsync("character", lockedChar.Id, file));
        await AssertLocked(() => _attachments.AddLinkAsync("character", lockedChar.Id, "https://example.test"));
        await AssertLocked(() => _attachments.UpdateAsync("character", lockedChar.Id, att.Id, "Renamed", "Note"));
        await AssertLocked(() => _attachments.RemoveAsync("character", lockedChar.Id, att.Id));
        await AssertLocked(() => _arcs.SaveAsync(lockedChar.Id, "Start", "End", []));

        // GroupsRpc.RenameAsync & DeleteAsync rewrite unlocked members and skip locked members.
        var harvested = await _groups.HarvestAsync();
        var groupId = harvested.Single(g => g.Name == "House").Id!;
        await _groups.RenameAsync(groupId, "Clan");
        var chars = await _entities.LoadCharactersAsync();
        Assert.Equal("House", chars.Single(c => c.Id == lockedChar.Id).Group);
        Assert.Equal("Clan", chars.Single(c => c.Id == openChar.Id).Group);

        // Locked character still exists after refused delete.
        Assert.Contains(chars, c => c.Id == lockedChar.Id);
    }

    private static async Task AssertLocked(Func<Task> action)
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(action);
        Assert.Equal(EntitiesRpc.LockedMessage, ex.Message);
    }

    // ── Bug 3: Custom entity primary field in ListAsync ─────────────

    [Fact]
    public async Task CustomEntityList_UsesPrimaryNonReferenceFieldAndFallsBackWhenNoScalarDefaultFields()
    {
        await _rpc.SaveCustomTypeAsync(new CustomTypeSpecDto("faction", "Faction", "Factions", [
            new("Members", "Members", "EntityRefList", "[]", ["character"], false),
            new("Leader", "Leader", "String", "", null, false),
            new("Motto", "Motto", "String", "", null, false)
        ], true, false, true));
        var factionId = (await _rpc.CreateAsync("faction", "Ravens")).GetProperty("id").GetString()!;
        await _rpc.UpdateAsync("faction", factionId, new() { ["Motto"] = "Nevermore" });
        // Primary field Leader is empty -> Detail reflects Leader (""), not Motto.
        Assert.Equal(string.Empty, (await _rpc.ListAsync("faction")).Single().Detail);

        await _rpc.UpdateAsync("faction", factionId, new() { ["Leader"] = "Lord Varis" });
        Assert.Equal("Lord Varis", (await _rpc.ListAsync("faction")).Single().Detail);

        // Custom type with no scalar default fields falls back to non-ref field value.
        await _rpc.SaveCustomTypeAsync(new CustomTypeSpecDto("order", "Order", "Orders", [
            new("Members", "Members", "EntityRefList", "[]", ["character"], false)
        ], false, false, false));
        var orderId = (await _rpc.CreateAsync("order", "Knights")).GetProperty("id").GetString()!;
        await _rpc.UpdateAsync("order", orderId, new() { ["Creed"] = "Honor" });
        Assert.Equal("Honor", (await _rpc.ListAsync("order")).Single().Detail);
    }

    // ── Bug 5: Location Parent cycle & World checks in UpdateAsync ──

    [Fact]
    public async Task UpdateAsync_LocationParent_RejectsSelfCycleDescendantCycleAndWorldParent()
    {
        var worldId = (await _rpc.CreateAsync("location", "Terra")).GetProperty("id").GetString()!;
        var realmId = (await _rpc.CreateAsync("location", "North")).GetProperty("id").GetString()!;
        var cityId = (await _rpc.CreateAsync("location", "Winter")).GetProperty("id").GetString()!;

        await _rpc.SetIsWorldAsync(worldId, true);
        await _rpc.UpdateAsync("location", realmId, new() { ["parent"] = "Terra" });
        await _rpc.UpdateAsync("location", cityId, new() { ["parent"] = "North" });

        // Self-parent rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _rpc.UpdateAsync("location", cityId, new() { ["parent"] = "Winter" }));
        // Descendant cycle rejected (North -> Winter -> North).
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _rpc.UpdateAsync("location", realmId, new() { ["parent"] = "Winter" }));
        // Assigning a parent to a World rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _rpc.UpdateAsync("location", worldId, new() { ["parent"] = "North" }));

        // Clearing parent is allowed.
        await _rpc.UpdateAsync("location", cityId, new() { ["parent"] = "" });
        Assert.Null((await _rpc.ListAsync("location")).Single(l => l.Id == cityId).Parent);
    }

    // ── Bug 7: World Bible attachments across books via AttachmentsRpc ─

    [Fact]
    public async Task AttachmentsRpc_WorldBibleEntryAttachmentResolvesInSecondBook()
    {
        var id = (await _rpc.CreateAsync("character", "Mira")).GetProperty("id").GetString()!;
        await _rpc.MoveToWorldBibleAsync("character", id);

        var doc = Path.Combine(_root, "bio.pdf");
        await File.WriteAllTextAsync(doc, "mira-bio");
        var added = await _attachments.AddAsync("character", id, doc);
        Assert.True(File.Exists(added[0].FullPath));

        var bookTwo = await _workspace.Projects.CreateBookAsync("Book Two");
        await _workspace.Projects.SwitchBookAsync(bookTwo.Id);

        var listed = await _attachments.ListAsync("character", id);
        Assert.Single(listed);
        Assert.True(File.Exists(listed[0].FullPath));
    }

    // ── Bug 16: Custom type key generation & traversal/reserved guard ─

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a:b")]
    [InlineData(".novalist")]
    [InlineData("Characters")]
    [InlineData("Locations")]
    [InlineData("Items")]
    [InlineData("Lore")]
    [InlineData("CON")]
    public async Task SaveCustomType_RejectsTraversalAndReservedTypeKeys(string badKey)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _rpc.SaveCustomTypeAsync(new CustomTypeSpecDto(
                badKey, "Bad", "Bads", [], true, false, true)));
    }

    [Theory]
    [InlineData("---")]
    [InlineData("Characters")]
    public async Task SaveCustomType_FallsBackToSafeGeneratedKeyWhenDisplayNameYieldsEmptyOrReservedStem(string displayName)
    {
        var types = await _rpc.SaveCustomTypeAsync(new CustomTypeSpecDto(
            null, displayName, null, [], true, false, true));
        var created = Assert.Single(types, t => t.DisplayName == displayName);
        Assert.StartsWith("custom_", created.TypeKey);
        Assert.Equal(created.TypeKey, created.FolderName);
    }

    // ── Bug 19: Empty EntityRefList omitted from Wiki Relationships ─

    [Fact]
    public async Task WikiArticle_OmitsEmptyEntityRefListFromRelationships()
    {
        await _rpc.SaveCustomTypeAsync(new CustomTypeSpecDto("guild", "Guild", "Guilds", [
            new("Members", "Members", "EntityRefList", "[]", ["character"], false)
        ], true, false, false));
        var guildId = (await _rpc.CreateAsync("guild", "Empty Guild")).GetProperty("id").GetString()!;

        var article = await _wiki.ArticleAsync("guild", guildId);
        Assert.Empty(article.Relationships);
    }
}
