using NSubstitute;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Novalist.Core.Utilities;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class PlanningDraftsWave5Tests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FileService _files = new();
    private readonly ProjectService _projects;

    public PlanningDraftsWave5Tests()
    {
        _projects = new ProjectService(_files);
    }

    public void Dispose() => _dir.Dispose();

    // ── Bug 2: Gregorian AddDays UTC adjustment ──

    [Fact]
    public void InWorldCalendar_AddDays_Gregorian_PreservesExactUtcDate()
    {
        var cal = new InWorldCalendarService();
        Assert.Equal("2024-03-10", cal.AddDays("2024-03-10T00:00:00Z", 0, null));
        Assert.Equal("2024-03-11", cal.AddDays("2024-03-10", 1, null));
        Assert.Equal("2024-03-09", cal.AddDays("2024-03-10", -1, null));
    }

    // ── Bug 4: Non-ASCII and punctuation-only story structure beat keys ──

    [Theory]
    [InlineData("البداية")]
    [InlineData("Кульминация")]
    [InlineData("转折点")]
    [InlineData("起承転結")]
    [InlineData("???")]
    [InlineData("---")]
    public void StoryStructureBeatKeys_NonAsciiAndPunctuationOnly_ProduceNonEmptyStableKeys(string title)
    {
        var beat = new StoryStructureBeat { Title = title };
        var key1 = StoryStructureBeatKeys.For(beat);
        var key2 = StoryStructureBeatKeys.For(new StoryStructureBeat { Title = title });

        Assert.False(string.IsNullOrWhiteSpace(key1));
        Assert.Equal(key1, key2);
    }

    [Fact]
    public async Task StoryStructureService_NonAsciiAndPunctuationBeats_BindAndDoNotDuplicateOnFillGaps()
    {
        await _projects.CreateProjectAsync(_dir.Path, "NonAscii", "Book");
        var chapter = await _projects.CreateChapterAsync("Chapter 1");
        _projects.CurrentProject!.CustomStructures.Add(new StoryStructureTemplate
        {
            Id = "custom-unicode",
            DisplayName = "Unicode",
            Beats =
            [
                new() { Title = "البداية", Description = "Arabic", TargetPercent = 10 },
                new() { Title = "Кульминация", Description = "Russian", TargetPercent = 50 },
                new() { Title = "起承転結", Description = "Japanese", TargetPercent = 80 },
                new() { Title = "!!!", Description = "Punctuation", TargetPercent = 95 }
            ]
        });
        await _projects.SaveProjectAsync();

        var service = new StoryStructureService(_projects);
        await service.SetTemplateAsync("custom-unicode");

        var firstFill = await service.FillGapsAsync();
        Assert.Equal(4, firstFill);
        Assert.All(service.Beats(), b => Assert.True(b.IsFilled));

        var secondFill = await service.FillGapsAsync();
        Assert.Equal(0, secondFill);
        Assert.Equal(4, _projects.GetScenesForChapter(chapter.Guid).Count);

        // Explicit bind/unbind also works with non-ASCII keys
        var scene = _projects.GetScenesForChapter(chapter.Guid)[0];
        var arabicKey = service.Beats()[0].Key;
        await service.SetSceneBeatAsync(chapter.Guid, scene.Id, null);
        Assert.False(service.Beats()[0].IsFilled);
        await service.SetSceneBeatAsync(chapter.Guid, scene.Id, arabicKey);
        Assert.True(service.Beats()[0].IsFilled);
    }

    // ── Bug 5: Clearing a scene's DateRange also clears legacy scene.Date ──

    [Fact]
    public async Task SetSceneDateRange_ClearingAlsoClearsLegacySceneDate()
    {
        await _projects.CreateProjectAsync(_dir.Path, "Dates", "Book");
        var chapter = await _projects.CreateChapterAsync("Chapter 1");
        var scene = await _projects.CreateSceneAsync(chapter.Guid, "Scene 1", "2024-05-01");
        await _projects.SetSceneDateRangeAsync(
            chapter.Guid, scene.Id, new StoryDateRange { Start = "2024-05-02", End = "2024-05-03" });
        Assert.Equal("2024-05-02", scene.Date);

        await _projects.SetSceneDateRangeAsync(chapter.Guid, scene.Id, null);

        Assert.Null(scene.DateRange);
        Assert.Equal(string.Empty, scene.Date);
        Assert.Null(StoryDateResolver.Resolve(scene, chapter, _projects.ActiveBook!.Acts));
    }

    // ── Bug 6: Book-level Canvas storage with legacy draft fallback ──

    [Fact]
    public async Task CanvasService_StoresAtBookRoot_FallsBackToLegacyDrafts_AndDeletesBoth()
    {
        await _projects.CreateProjectAsync(_dir.Path, "Boards", "Book");
        var draft1 = _projects.ActiveBook!.ActiveDraftId;
        var draft1Root = _projects.ActiveDraftRoot!;
        var bookRoot = _projects.ActiveBookRoot!;

        // Simulate a legacy canvas stored in Draft 1's Canvases/ folder
        var legacyId = "canvas-legacy-1";
        var legacyDir = Path.Combine(draft1Root, "Canvases");
        Directory.CreateDirectory(legacyDir);
        var legacyPath = Path.Combine(legacyDir, $"{legacyId}.json");
        await File.WriteAllTextAsync(legacyPath, $$"""
        {
          "id": "{{legacyId}}",
          "name": "Legacy Board",
          "cards": [{ "id": "c1", "title": "Old card", "text": "", "x": 10, "y": 20, "width": 200, "height": 120, "color": "", "sceneId": "", "chapterGuid": "", "entityId": "" }],
          "connectors": [],
          "panX": 0,
          "panY": 0,
          "zoom": 1
        }
        """);
        _projects.ActiveBook.Canvases.Add(new CanvasReference
        {
            Id = legacyId,
            Name = "Legacy Board",
            FileName = $"{legacyId}.json"
        });
        await _projects.SaveProjectAsync();

        var canvasService = new CanvasService(_projects, _files);
        Assert.Equal(Path.Combine(bookRoot, "Canvases"), canvasService.GetCanvasRoot());

        // Cloning Draft 1 should NOT duplicate legacy Canvases/ into Draft 2
        var draft2 = await _projects.CreateDraftAsync("Draft 2", cloneFromDraftId: draft1);
        var draft2CanvasesDir = Path.Combine(bookRoot, "Drafts", draft2.FolderName, "Canvases");
        Assert.False(Directory.Exists(draft2CanvasesDir));

        // Loading while on Draft 1 finds the legacy board in ActiveDraftRoot/Canvases
        var fromDraft1 = await canvasService.LoadAsync(legacyId);
        Assert.NotNull(fromDraft1);
        Assert.Single(fromDraft1!.Cards);

        // Switching to Draft 2 STILL finds the legacy board via book.Drafts fallback
        await _projects.SwitchDraftAsync(draft2.Id);
        var fromDraft2 = await canvasService.LoadAsync(legacyId);
        Assert.NotNull(fromDraft2);
        Assert.Single(fromDraft2!.Cards);

        // Saving migrates the board to book-level Canvases/
        await canvasService.SaveAsync(fromDraft2);
        var canonicalPath = Path.Combine(bookRoot, "Canvases", $"{legacyId}.json");
        Assert.True(File.Exists(canonicalPath));

        // Deleting removes BOTH the canonical file and the legacy draft copy
        Assert.True(await canvasService.DeleteAsync(legacyId));
        Assert.False(File.Exists(canonicalPath));
        Assert.False(File.Exists(legacyPath));
        Assert.Empty(_projects.ActiveBook.Canvases);
    }

    [Fact]
    public async Task CanvasService_NewBoardPersistsAcrossDraftSwitches()
    {
        await _projects.CreateProjectAsync(_dir.Path, "Boards2", "Book");
        var draft1 = _projects.ActiveBook!.ActiveDraftId;
        var draft2 = await _projects.CreateDraftAsync("Draft 2", cloneFromDraftId: draft1);

        var sut = new CanvasService(_projects, _files);
        var created = await sut.CreateAsync("Plot Board");
        created.Cards.Add(new CanvasCard { Id = "c1", Title = "Beat 1" });
        await sut.SaveAsync(created);

        await _projects.SwitchDraftAsync(draft2.Id);
        var loaded = await sut.LoadAsync(created.Id);
        Assert.NotNull(loaded);
        Assert.Equal("Beat 1", Assert.Single(loaded!.Cards).Title);
    }

    [Fact]
    public async Task CanvasService_WhenOnlyDraftRootPresent_LegacyRootsIsEmptyAndMissingReturnsNull()
    {
        var project = Substitute.For<IProjectService>();
        var files = new InMemoryFileService();
        var book = new BookData();
        book.Canvases.Add(new CanvasReference { Id = "missing", Name = "Missing", FileName = "missing.json" });
        project.ActiveBook.Returns(book);
        project.ActiveBookRoot.Returns((string?)null);
        project.ActiveDraftRoot.Returns("/draft-only");
        var sut = new CanvasService(project, files);

        Assert.Null(await sut.LoadAsync("missing"));
        Assert.True(await sut.DeleteAsync("missing"));
    }

    // ── Bug 9d: DraftTransferService updates WordCount, Title, and Synopsis ──

    [Fact]
    public async Task DraftTransferService_UpdatesWordCountTitleAndSynopsisOnOverwriteAndCopy()
    {
        await _projects.CreateProjectAsync(_dir.Path, "TransferMeta", "Book");
        var chapter = await _projects.CreateChapterAsync("One");
        var scene = await _projects.CreateSceneAsync(chapter.Guid, "Old Title");
        scene.Synopsis = "Old synopsis";
        scene.WordCount = 2;
        await _projects.SaveScenesAsync();
        await _projects.WriteSceneContentAsync(chapter, scene, "<p>Two words.</p>");

        var draft1 = _projects.ActiveBook!.ActiveDraftId;
        var draft2 = await _projects.CreateDraftAsync("Draft 2", cloneFromDraftId: draft1);

        await _projects.SwitchDraftAsync(draft2.Id);
        var d2Chapter = _projects.GetChaptersOrdered().Single();
        var d2Scene = _projects.GetScenesForChapter(d2Chapter.Guid).Single();
        d2Scene.Title = "Updated Title";
        d2Scene.Synopsis = "Updated synopsis";
        await _projects.SaveScenesAsync();
        await _projects.WriteSceneContentAsync(d2Chapter, d2Scene, "<p>One two three four five.</p>");
        var brandNew = await _projects.CreateSceneAsync(d2Chapter.Guid, "Brand New");
        await _projects.WriteSceneContentAsync(d2Chapter, brandNew, "<p>Three fresh words.</p>");

        var transfer = new DraftTransferService(_projects, _files);
        var result = await transfer.TransferAsync(draft2.Id, draft1, [chapter.Guid], [], move: false);
        Assert.Equal(2, result.Scenes);
        Assert.Equal(1, result.Replaced);

        await _projects.SwitchDraftAsync(draft1);
        var targetScenes = _projects.GetScenesForChapter(chapter.Guid);
        var overwritten = targetScenes.Single(s => s.Id == scene.Id);
        Assert.Equal("Updated Title", overwritten.Title);
        Assert.Equal("Updated synopsis", overwritten.Synopsis);
        Assert.Equal(5, overwritten.WordCount);

        var copied = targetScenes.Single(s => s.Id == brandNew.Id);
        Assert.Equal(3, copied.WordCount);
    }

    // ── Bug 10c/d: DraftCompareService preserves SceneId and updates WordCount ──

    [Fact]
    public async Task DraftCompareService_TakeScene_UpdatesWordCountAndPreservesRemovedSceneId()
    {
        await _projects.CreateProjectAsync(_dir.Path, "CompareTake", "Book");
        var chapter = await _projects.CreateChapterAsync("One");
        var sceneA = await _projects.CreateSceneAsync(chapter.Guid, "Scene A");
        sceneA.Synopsis = "Original synopsis";
        await _projects.SaveScenesAsync();
        await _projects.WriteSceneContentAsync(chapter, sceneA, "<p>One two three four.</p>");
        var sceneB = await _projects.CreateSceneAsync(chapter.Guid, "Scene B");
        sceneB.Synopsis = "Cut scene synopsis";
        await _projects.SaveScenesAsync();
        await _projects.WriteSceneContentAsync(chapter, sceneB, "<p>Alpha beta gamma.</p>");

        var draft1 = _projects.ActiveBook!.ActiveDraftId;
        var draft2 = await _projects.CreateDraftAsync("Draft 2", cloneFromDraftId: draft1);

        await _projects.SwitchDraftAsync(draft2.Id);
        var d2Chapter = _projects.GetChaptersOrdered().Single();
        var d2SceneA = _projects.GetScenesForChapter(d2Chapter.Guid).Single(s => s.Id == sceneA.Id);
        d2SceneA.WordCount = 1;
        await _projects.SaveScenesAsync();
        await _projects.WriteSceneContentAsync(d2Chapter, d2SceneA, "<p>Short.</p>");
        await _projects.DeleteSceneAsync(d2Chapter.Guid, sceneB.Id);

        var compare = new DraftCompareService(_projects, _files);

        // Take changed scene -> word count updates
        Assert.True(await compare.TakeSceneAsync(draft1, sceneA.Id));
        Assert.Equal(4, _projects.GetScenesForChapter(d2Chapter.Guid).Single(s => s.Id == sceneA.Id).WordCount);

        // Take removed scene -> preserves original scene ID, synopsis, and word count
        Assert.True(await compare.TakeSceneAsync(draft1, sceneB.Id));
        var restored = _projects.GetScenesForChapter(d2Chapter.Guid).Single(s => s.Id == sceneB.Id);
        Assert.Equal(sceneB.Id, restored.Id);
        Assert.Equal("Cut scene synopsis", restored.Synopsis);
        Assert.Equal(3, restored.WordCount);

        // Compare now reports both scenes as Same (no duplicate added/removed)
        var after = await compare.CompareAsync(draft1, draft2.Id);
        Assert.NotNull(after);
        Assert.Equal(2, after!.SameCount);
        Assert.Equal(0, after.RemovedCount);
        Assert.Equal(0, after.AddedCount);
    }

    // ── Bug 11: TimelineDependencies with Custom In-World Calendar ──

    [Fact]
    public void TimelineDependencies_CustomCalendar_ResolvesMonthsOver12NegativeYearsAndSpans()
    {
        var calendar = new InWorldCalendar
        {
            Type = InWorldCalendarType.Custom,
            MonthNames = Enumerable.Range(1, 14).Select(i => $"M{i}").ToList(),
            DaysPerMonth = Enumerable.Repeat(10, 14).ToList()
        };

        var anchor = new TimelineManualEvent { Id = "a", Date = "-500.14.8", EndDate = "-499.1.5" };
        var fromStart = new TimelineManualEvent
        {
            Id = "b", Date = "0.1.1", EndDate = "0.1.6",
            DependsOnEventId = "a", DependsOnOffsetDays = 5
        };
        var fromEnd = new TimelineManualEvent
        {
            Id = "c", Date = "", EndDate = "",
            DependsOnEventId = "a", DependsOnOffsetDays = 2, DependsOnFrom = TimelineDependencies.FromEnd
        };
        var fallbackAnchor = new TimelineManualEvent { Id = "d", Date = "0.13.9", EndDate = "" };
        var fromEndFallback = new TimelineManualEvent
        {
            Id = "e", Date = "1.1.5", EndDate = "1.1.2",
            DependsOnEventId = "d", DependsOnOffsetDays = 3, DependsOnFrom = TimelineDependencies.FromEnd
        };
        var badAnchor = new TimelineManualEvent { Id = "bad", Date = "sometime" };
        var badDep = new TimelineManualEvent { Id = "f", Date = "2.1.1", DependsOnEventId = "bad", DependsOnOffsetDays = 4 };
        var alreadyPlaced = new TimelineManualEvent { Id = "g", Date = "-499.1.3", DependsOnEventId = "a", DependsOnOffsetDays = 5 };

        var result = TimelineDependencies.Resolve(
            [anchor, fromStart, fromEnd, fallbackAnchor, fromEndFallback, badAnchor, badDep, alreadyPlaced],
            calendar);

        // -500.14.8 + 5 days (10-day months, 14 months/year) => -499.1.3, length 5 => -499.1.8
        Assert.Equal("-499.1.3", fromStart.Date);
        Assert.Equal("-499.1.8", fromStart.EndDate);
        // -499.1.5 + 2 days => -499.1.7
        Assert.Equal("-499.1.7", fromEnd.Date);
        // 0.13.9 + 3 days => 0.14.2 (inverted end stays untouched)
        Assert.Equal("0.14.2", fromEndFallback.Date);
        Assert.Equal("1.1.2", fromEndFallback.EndDate);
        // Unparseable anchor leaves dependent untouched
        Assert.Equal("2.1.1", badDep.Date);
        // Already at target is not reported as moved
        Assert.DoesNotContain(result.Moved, m => m.EventId == "g");
        Assert.Contains(result.Moved, m => m.EventId == "b");
    }

    // ── Bug 12: SceneBulkService shifts inherited Chapter and Act dates ──

    [Fact]
    public async Task SceneBulkService_ShiftsAndPreviewsInheritedChapterAndActDates()
    {
        await _projects.CreateProjectAsync(_dir.Path, "BulkInherited", "Book");
        var book = _projects.ActiveBook!;
        book.Acts.Add(new ActData
        {
            Name = "Act I",
            DateRange = new StoryDateRange { Start = "2026-04-01", End = "2026-04-03" }
        });
        var ch1 = await _projects.CreateChapterAsync("Chapter 1");
        ch1.DateRange = new StoryDateRange { Start = "2026-03-10", End = "2026-03-12" };
        var s1 = await _projects.CreateSceneAsync(ch1.Guid, "Inherits Chapter");

        var ch2 = await _projects.CreateChapterAsync("Chapter 2");
        ch2.Act = "Act I";
        var s2 = await _projects.CreateSceneAsync(ch2.Guid, "Inherits Act");

        var ch3 = await _projects.CreateChapterAsync("Chapter 3");
        ch3.DateRange = new StoryDateRange { Note = "note only" };
        var s3 = await _projects.CreateSceneAsync(ch3.Guid, "Inherits Note Only");
        await _projects.SaveProjectAsync();

        var bulk = new SceneBulkService(_projects, new InWorldCalendarService());
        var preview = bulk.PreviewDateShift([s1.Id, s2.Id, s3.Id], 2);
        Assert.Equal("2026-03-10", preview[0].Before);
        Assert.Equal("2026-03-12", preview[0].After);
        Assert.Equal("2026-04-01", preview[1].Before);
        Assert.Equal("2026-04-03", preview[1].After);
        Assert.Equal(string.Empty, preview[2].Before);

        var moved = await bulk.ShiftDatesAsync([s1.Id, s2.Id, s3.Id], 2);
        Assert.Equal(2, moved);
        Assert.Equal("2026-03-12", s1.DateRange!.Start);
        Assert.Equal("2026-03-14", s1.DateRange.End);
        Assert.Equal("2026-04-03", s2.DateRange!.Start);
        Assert.Equal("2026-04-05", s2.DateRange.End);
        Assert.Null(s3.DateRange);
    }

    // ── Bug 14: PlotlineService.DeleteAsync cleans orphan PlotlineNotes ──

    [Fact]
    public async Task PlotlineService_DeleteAsync_RemovesOrphanPlotlineNotes()
    {
        var project = Substitute.For<IProjectService>();
        var book = new BookData();
        book.Plotlines.Add(new PlotlineData { Id = "p1" });
        book.Plotlines.Add(new PlotlineData { Id = "p2" });
        project.ActiveBook.Returns(book);

        var chapter = new ChapterData { Guid = "c1" };
        var sceneOnlyNote = new SceneData
        {
            Id = "s1",
            PlotlineIds = null,
            PlotlineNotes = new Dictionary<string, string> { ["p1"] = "orphan" }
        };
        var sceneMultiNotes = new SceneData
        {
            Id = "s2",
            PlotlineIds = ["p1", "p2"],
            PlotlineNotes = new Dictionary<string, string> { ["p1"] = "gone", ["p2"] = "kept" }
        };
        project.GetChaptersOrdered().Returns([chapter]);
        project.GetScenesForChapter("c1").Returns([sceneOnlyNote, sceneMultiNotes]);

        var sut = new PlotlineService(project);
        await sut.DeleteAsync("p1");

        Assert.Null(sceneOnlyNote.PlotlineNotes);
        Assert.NotNull(sceneMultiNotes.PlotlineNotes);
        Assert.False(sceneMultiNotes.PlotlineNotes!.ContainsKey("p1"));
        Assert.Equal("kept", sceneMultiNotes.PlotlineNotes["p2"]);
    }
}
