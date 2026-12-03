using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class CodexWave4CoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ProjectService _projects = new(new FileService());
    private readonly EntityService _entities;

    public CodexWave4CoreTests()
    {
        _projects.CreateProjectAsync(_dir.Path, "Wave4", "Book One").GetAwaiter().GetResult();
        _entities = new EntityService(_projects);
    }

    public void Dispose() => _dir.Dispose();

    // ── Bug 6: EntityRenameService ──────────────────────────────────

    [Fact]
    public async Task RenameCascade_UpdatesLocationsItemsLoreOverridesAndCommaSeparatedTargets()
    {
        var hero = new CharacterData { Name = "Elena" };
        var ally = new CharacterData
        {
            Name = "Marcus",
            Relationships =
            [
                new EntityRelationship { Role = "allies", Target = "Elena, Lyra" },
                new EntityRelationship { Role = "rivals", Target = "Lyra, Bram" }
            ],
            ChapterOverrides =
            [
                new CharacterOverride { Chapter = "ch1", Relationships = null },
                new CharacterOverride
                {
                    Chapter = "ch2",
                    Relationships = [new EntityRelationship { Role = "mentor", Target = "Elena" }]
                }
            ]
        };
        var place = new LocationData
        {
            Name = "Citadel",
            Relationships = [new EntityRelationship { Role = "ruler", Target = "Elena" }]
        };
        var relic = new ItemData
        {
            Name = "Crown",
            Relationships = [new EntityRelationship { Role = "owner", Target = "Lyra, Elena" }]
        };
        var lore = new LoreData
        {
            Name = "Oath",
            Relationships = [new EntityRelationship { Role = "sworn by", Target = "Elena" }]
        };
        await _entities.SaveCharacterAsync(hero);
        await _entities.SaveCharacterAsync(ally);
        await _entities.SaveLocationAsync(place);
        await _entities.SaveItemAsync(relic);
        await _entities.SaveLoreAsync(lore);

        var renamer = new EntityRenameService(_projects, _entities);
        var report = await renamer.CascadeAsync(hero.Id, "Elena", "Helena");

        Assert.Equal(5, report.RelationshipsUpdated);
        var reloadedAlly = (await _entities.LoadCharactersAsync()).Single(c => c.Id == ally.Id);
        Assert.Equal("Helena, Lyra", reloadedAlly.Relationships[0].Target);
        Assert.Equal("Lyra, Bram", reloadedAlly.Relationships[1].Target);
        Assert.Equal("Helena", reloadedAlly.ChapterOverrides[1].Relationships![0].Target);
        Assert.Equal("Helena", (await _entities.LoadLocationsAsync()).Single(l => l.Id == place.Id).Relationships[0].Target);
        Assert.Equal("Lyra, Helena", (await _entities.LoadItemsAsync()).Single(i => i.Id == relic.Id).Relationships[0].Target);
        Assert.Equal("Helena", (await _entities.LoadLoreAsync()).Single(l => l.Id == lore.Id).Relationships[0].Target);
    }

    // ── Bug 7: World Bible media & attachment paths across books ───

    [Fact]
    public async Task MoveEntityToWorldBible_RewritesBookRelativeImagesOverrideImagesAndAttachmentsAcrossBooks()
    {
        var sourceImg = Path.Combine(_dir.Path, "portrait.png");
        var sourceScar = Path.Combine(_dir.Path, "scar.png");
        var sourcePdf = Path.Combine(_dir.Path, "deed.pdf");
        await File.WriteAllBytesAsync(sourceImg, [1, 2, 3, 4]);
        await File.WriteAllBytesAsync(sourceScar, [5, 6, 7, 8]);
        await File.WriteAllTextAsync(sourcePdf, "deed-content");

        var relImg = await _entities.ImportImageAsync(sourceImg);
        var relScar = await _entities.ImportImageAsync(sourceScar);
        var relPdf = await _entities.ImportAttachmentAsync(sourcePdf);
        var alreadyRelative = "./" + _entities.ResolveProjectRelativeImage(relImg);

        var character = new CharacterData
        {
            Name = "Kael",
            Images =
            [
                new EntityImage { Name = "Portrait", Path = relImg },
                new EntityImage { Name = "AlreadyPrefixed", Path = alreadyRelative }
            ],
            Attachments =
            [
                new EntityAttachment { Name = "Deed", Path = relPdf, Kind = AttachmentKind.Document },
                new EntityAttachment { Name = "Link", Url = "https://example.test", Kind = AttachmentKind.Link },
                new EntityAttachment { Name = "Prefixed", Path = "./" + _entities.ResolveProjectRelativeAttachment(relPdf), Kind = AttachmentKind.Document }
            ],
            ChapterOverrides =
            [
                new CharacterOverride
                {
                    Chapter = "ch1",
                    Images = [new EntityImage { Name = "Scar", Path = relScar }]
                },
                new CharacterOverride
                {
                    Chapter = "ch2",
                    Images = null
                }
            ]
        };
        await _entities.SaveCharacterAsync(character);

        // Also test a plain entity with no media and a non-object JSON file + missing file.
        var plain = new LocationData { Name = "Harbour" };
        await _entities.SaveLocationAsync(plain);
        var nonObjectId = "non-object";
        var nonObjectPath = Path.Combine(_projects.ActiveBookRoot!, _projects.ActiveBook!.LoreFolder, $"{nonObjectId}.json");
        await File.WriteAllTextAsync(nonObjectPath, "[]");

        await _entities.MoveEntityToWorldBibleAsync(EntityType.Character, character.Id);
        await _entities.MoveEntityToWorldBibleAsync(EntityType.Location, plain.Id);
        await _entities.MoveEntityToWorldBibleAsync(EntityType.Lore, nonObjectId);
        await _entities.MoveEntityToWorldBibleAsync(EntityType.Item, "does-not-exist");

        // Switch to Book Two and verify all media paths still resolve to real files.
        var bookTwo = await _projects.CreateBookAsync("Book Two");
        await _projects.SwitchBookAsync(bookTwo.Id);

        var moved = (await _entities.LoadCharactersAsync()).Single(c => c.Id == character.Id);
        Assert.True(moved.IsWorldBible);
        Assert.StartsWith("./", moved.Images[0].Path);
        Assert.Equal(alreadyRelative, moved.Images[1].Path);
        Assert.StartsWith("./", moved.ChapterOverrides[0].Images![0].Path);
        Assert.StartsWith("./", moved.Attachments[0].Path);
        Assert.Equal(string.Empty, moved.Attachments[1].Path);
        Assert.True(File.Exists(_entities.GetImageFullPath(moved.Images[0].Path)));
        Assert.True(File.Exists(_entities.GetImageFullPath(moved.ChapterOverrides[0].Images![0].Path)));
        Assert.True(File.Exists(_entities.GetAttachmentFullPath(moved.Attachments[0].Path)));
    }

    [Fact]
    public async Task MoveCustomEntityToWorldBible_RewritesImagesAndWorldBibleAttachmentsWorkAcrossBooks()
    {
        await _entities.SaveCustomEntityTypeAsync(new CustomEntityTypeDefinition
        {
            TypeKey = "guild",
            DisplayName = "Guild",
            FolderName = "guild"
        });
        var sourceImg = Path.Combine(_dir.Path, "crest.png");
        var sourceDoc = Path.Combine(_dir.Path, "charter.txt");
        await File.WriteAllBytesAsync(sourceImg, [9, 8, 7]);
        await File.WriteAllTextAsync(sourceDoc, "charter");

        var relImg = await _entities.ImportImageAsync(sourceImg);
        var custom = new CustomEntityData
        {
            EntityTypeKey = "guild",
            Name = "Watch",
            Images = [new EntityImage { Name = "Crest", Path = relImg }]
        };
        await _entities.SaveCustomEntityAsync(custom);
        await _entities.MoveCustomEntityToWorldBibleAsync("guild", custom.Id);

        var wbAttFirst = await _entities.ImportAttachmentAsync(sourceDoc, isWorldBible: true);
        var wbAttDedup = await _entities.ImportAttachmentAsync(sourceDoc, isWorldBible: true);
        Assert.StartsWith("./", wbAttFirst);
        Assert.Equal(wbAttFirst, wbAttDedup);

        var bookTwo = await _projects.CreateBookAsync("Book Two");
        await _projects.SwitchBookAsync(bookTwo.Id);

        var moved = (await _entities.LoadCustomEntitiesAsync("guild")).Single(e => e.Id == custom.Id);
        Assert.StartsWith("./", moved.Images[0].Path);
        Assert.True(File.Exists(_entities.GetImageFullPath(moved.Images[0].Path)));
        Assert.True(File.Exists(_entities.GetAttachmentFullPath(wbAttFirst)));
        Assert.Equal(wbAttFirst[2..], _entities.ResolveProjectRelativeAttachment(wbAttFirst));
    }

    [Fact]
    public void GetAttachmentFullPath_ThrowsWithoutProjectLoaded()
    {
        var unloaded = new EntityService(new ProjectService(new FileService()));
        Assert.Throws<InvalidOperationException>(() => unloaded.GetAttachmentFullPath("Attachments/a.pdf"));
    }

    // ── Bug 14: UnlinkedMentionService ──────────────────────────────

    [Fact]
    public async Task UnlinkedMentions_RespectsMatchSettingsGroupsPerEntityAndLoadsCustomNames()
    {
        var rose = new CharacterData
        {
            Name = "Rose",
            Surname = "Vance",
            Match = new EntityMatchSettings
            {
                CaseSensitive = true,
                Exclusions = [" ", "rose garden", "she rose"]
            }
        };
        await _entities.SaveCharacterAsync(rose);

        await _entities.SaveCustomEntityTypeAsync(new CustomEntityTypeDefinition
        {
            TypeKey = "faction",
            DisplayName = "Faction",
            FolderName = "faction"
        });
        var watch = new CustomEntityData { EntityTypeKey = "faction", Name = "Iron Watch" };
        await _entities.SaveCustomEntityAsync(watch);

        var chapter = await _projects.CreateChapterAsync("Chapter 1");
        var scene1 = await _projects.CreateSceneAsync(chapter.Guid, "Scene 1");
        var scene2 = await _projects.CreateSceneAsync(chapter.Guid, "Scene 2");

        rose.Match.IgnoredSceneIds.Add(scene2.Id);
        await _entities.SaveCharacterAsync(rose);

        // Scene 1: "Rose Vance" (1), "Rose" before "rose garden" (1), excluded "Rose garden" (0),
        // excluded "she Rose" (0), wrong-case "rose" (0), and custom entity "Iron Watch" (1).
        await _projects.WriteSceneContentAsync(chapter, scene1,
            "<p>Rose Vance walked past Rose near the Rose garden while she Rose a rose for the Iron Watch.</p>");
        await _projects.WriteSceneContentAsync(chapter, scene2,
            "<p>Rose Vance appeared in an ignored scene.</p>");

        var sut = new UnlinkedMentionService(_projects, _entities);
        var found = await sut.FindAsync();

        // Grouped once per (scene, entity) — never duplicated for Rose + Rose Vance.
        var roseHit = Assert.Single(found, m => m.EntityId == rose.Id);
        Assert.Equal(scene1.Id, roseHit.SceneId);
        Assert.Equal("Rose Vance", roseHit.EntityName);
        Assert.Equal(2, roseHit.Count);

        var watchHit = Assert.Single(found, m => m.EntityId == watch.Id);
        Assert.Equal("Iron Watch", watchHit.EntityName);
        Assert.Equal("faction", watchHit.TypeKey);

        // Ignored scene is also refused by LinkAsync.
        Assert.Equal(0, await sut.LinkAsync(chapter.Guid, scene2.Id, rose.Id));

        // Linking Scene 1 wraps only the 2 allowed occurrences ("Rose Vance" and standalone "Rose").
        Assert.Equal(2, await sut.LinkAsync(chapter.Guid, scene1.Id, rose.Id));
        var html = await _projects.ReadSceneContentAsync(chapter, scene1);
        Assert.Contains(">Rose Vance</span>", html);
        Assert.Contains("near the Rose garden", html);
        Assert.Contains("she Rose a rose", html);
        Assert.DoesNotContain(await sut.FindAsync(), m => m.EntityId == rose.Id);
    }

    [Fact]
    public async Task UnlinkedMentionService_AdvancesPastEarlierNonOverlappingExclusionInWindow()
    {
        var chapter = await _projects.CreateChapterAsync("Chapter Exclusion");
        var scene = await _projects.CreateSceneAsync(chapter.Guid, "Scene Exclusion");
        await _projects.WriteSceneContentAsync(chapter, scene, "<p>Rose garden Rose stood nearby.</p>");

        var rose = new CharacterData
        {
            Name = "Rose",
            Match = new EntityMatchSettings { Exclusions = ["se"] }
        };
        await _entities.SaveCharacterAsync(rose);

        var sut = new UnlinkedMentionService(_projects, _entities);
        var hit = Assert.Single(await sut.FindAsync(), m => m.EntityId == rose.Id);
        Assert.Equal(2, hit.Count);
    }

    // ── Bug 16: SanitizeFileName Windows reserved & cross-OS chars ──

    [Theory]
    [InlineData("Book: <One>?/\\|*\"Two", "Book OneTwo")]
    [InlineData("CON", "_CON")]
    [InlineData("nul", "_nul")]
    [InlineData("COM1", "_COM1")]
    [InlineData("LPT9.txt", "_LPT9.txt")]
    [InlineData("Control", "Control")]
    [InlineData("???", "")]
    [InlineData("...", "")]
    public void SanitizeFileName_StripsCrossOsCharsAndPrefixesWindowsReservedNames(string input, string expected)
    {
        Assert.Equal(expected, ProjectService.SanitizeFileName(input));
    }

    [Fact]
    public async Task CreateBook_WithWindowsReservedName_CreatesSafePrefixedFolder()
    {
        var book = await _projects.CreateBookAsync("CON");
        Assert.Equal("_CON", book.FolderName);
        Assert.True(Directory.Exists(Path.Combine(_projects.ProjectRoot!, book.FolderName)));
    }
}
