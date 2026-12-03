using Novalist.Backend;
using Novalist.Backend.Rpc;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed class PlanningDraftsWave5BackendTests : IDisposable
{
    private readonly string _root;
    private readonly Workspace _workspace;

    public PlanningDraftsWave5BackendTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nl-w5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _workspace = new Workspace(Path.Combine(_root, "settings"));
        _workspace.Projects.CreateProjectAsync(_root, "Wave5Novel", "Book").GetAwaiter().GetResult();
        _workspace.OpenProjectAsync(_workspace.Projects.ProjectRoot!).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _workspace.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    // ── Bug 1: Structure validation errors return conflict instead of retryable ──

    [Fact]
    public async Task WritingStructure_ValidationErrorsReturnConflictInsteadOfRetryable()
    {
        var book = _workspace.Projects.ActiveBook!;
        var rpc = new WritingRpc(_workspace);

        var created = await rpc.StructureAsync(new("act-1", 0, book.Id, book.ActiveDraftId, new CreateActCommand("Act I", null)));
        Assert.Equal("committed", created.Status);

        var duplicate = await rpc.StructureAsync(new("act-dup", 0, book.Id, book.ActiveDraftId, new CreateActCommand("Act I", null)));
        Assert.Equal("conflict", duplicate.Status);
        Assert.Equal("duplicate-act-name", duplicate.ErrorCode);

        var invalidName = await rpc.StructureAsync(new("act-blank", 0, book.Id, book.ActiveDraftId, new CreateActCommand("  ", null)));
        Assert.Equal("conflict", invalidName.Status);
        Assert.Equal("invalid-act-name", invalidName.ErrorCode);

        var missingAct = await rpc.StructureAsync(new("act-missing", 0, book.Id, book.ActiveDraftId, new RemoveActCommand("NoSuchAct")));
        Assert.Equal("conflict", missingAct.Status);
        Assert.Equal("act-not-found", missingAct.ErrorCode);

        var badDestChapter = await rpc.StructureAsync(new("move-bad-ch", 0, book.Id, book.ActiveDraftId, new MoveScenesCommand(["s1"], "missing-ch", null)));
        Assert.Equal("conflict", badDestChapter.Status);
        Assert.Equal("Unknown destination chapter.", badDestChapter.ErrorCode);

        // Premise conflict hits conflicting-reference prefix branch
        var currentBook = _workspace.Projects.ActiveBook!;
        currentBook.Premise.Acts["Act I"] = "First";
        currentBook.Premise.Acts["Act II"] = "Second";
        await _workspace.Projects.SaveProjectAsync();
        var refConflict = await rpc.StructureAsync(new("act-ref-conflict", 0, book.Id, book.ActiveDraftId, new RenameActCommand("Act I", "Act II")));
        Assert.Equal("conflict", refConflict.Status);
        Assert.StartsWith("conflicting-reference", refConflict.ErrorCode);

        // Interleaved acts trigger act-repair-required
        var c1 = await _workspace.Projects.CreateChapterAsync("C1");
        var c2 = await _workspace.Projects.CreateChapterAsync("C2");
        var c3 = await _workspace.Projects.CreateChapterAsync("C3");
        c1.Act = "Act I";
        c2.Act = "Act X";
        c3.Act = "Act I";
        await _workspace.Projects.SaveProjectAsync();

        var needsRepair = await rpc.StructureAsync(new("act-repair", 0, book.Id, book.ActiveDraftId, new CreateActCommand("Act III", null)));
        Assert.Equal("conflict", needsRepair.Status);
        Assert.Equal("act-repair-required", needsRepair.ErrorCode);

        var stalePreview = await rpc.StructureAsync(new("act-stale", 0, book.Id, book.ActiveDraftId, new RegroupActsCommand("token-a", "token-b")));
        Assert.Equal("conflict", stalePreview.Status);
        Assert.Equal("stale-act-preview", stalePreview.ErrorCode);
    }

    // ── Bug 3 & 11: TimelineRpc entity IDs, Stage, ChapterStatus, Custom Calendar SortDate & Dependencies ──

    [Fact]
    public async Task TimelineRpc_PopulatesEntityIdsStageChapterStatusAndResolvesManualLinks()
    {
        var entities = new EntityService(_workspace.Projects);
        var mira = new CharacterData { Id = "char-mira", Name = "Mira" };
        var harbor = new LocationData { Id = "loc-harbor", Name = "Harbor" };
        await entities.SaveCharacterAsync(mira);
        await entities.SaveLocationAsync(harbor);

        var chapter = await _workspace.Projects.CreateChapterAsync("Arrival", "2024-03-01");
        chapter.Status = ChapterStatus.Revised;
        await _workspace.Projects.SaveProjectAsync();

        var scene = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Dockside", "2024-03-02");
        scene.Cast = [mira.Id, harbor.Id];
        scene.Stage = "draft";
        scene.PlotlineIds = ["pl-1"];
        await _workspace.Projects.SaveScenesAsync();

        var timelineRpc = new TimelineRpc(_workspace);
        await timelineRpc.SaveEventAsync(
            null, "Treaty", "2024-03-03", "Signed", "plot", chapter.Guid,
            characters: ["Mira"], locations: ["Harbor"]);

        var dto = await timelineRpc.Get();
        var events = dto.Groups.SelectMany(g => g.Events).ToArray();

        var chapterEvent = Assert.Single(events, e => e.Source == "chapter");
        Assert.Equal("Revised", chapterEvent.ChapterStatus);

        var sceneEvent = Assert.Single(events, e => e.Source == "scene");
        Assert.Equal(["char-mira"], sceneEvent.CharacterIds);
        Assert.Equal(["loc-harbor"], sceneEvent.LocationIds);
        Assert.Equal("draft", sceneEvent.Stage);
        Assert.Equal("Revised", sceneEvent.ChapterStatus);

        var manualEvent = Assert.Single(events, e => e.IsManual);
        Assert.Equal(["char-mira"], manualEvent.CharacterIds);
        Assert.Equal(["loc-harbor"], manualEvent.LocationIds);
        Assert.Equal("Revised", manualEvent.ChapterStatus);
    }

    [Fact]
    public async Task TimelineRpc_CustomCalendar_ComputesOrdinalSortDatesAndResolvesDependencies()
    {
        _workspace.Projects.ActiveBook!.Calendar = new InWorldCalendar
        {
            Type = InWorldCalendarType.Custom,
            MonthNames = Enumerable.Range(1, 14).Select(i => $"M{i}").ToList(),
            DaysPerMonth = Enumerable.Repeat(10, 14).ToList()
        };
        await _workspace.Projects.SaveProjectAsync();

        var timelineRpc = new TimelineRpc(_workspace);
        await timelineRpc.SaveEventAsync(null, "Siege", "-500.14.8", "", "world", null, endDate: "-499.1.5");
        var siege = _workspace.Projects.ProjectSettings.Timeline.ManualEvents.Single(e => e.Title == "Siege");
        await timelineRpc.SaveEventAsync(null, "Unreadable", "sometime", "", "plot", null);
        await timelineRpc.SaveEventAsync(null, "Aftermath", "", "", "plot", null,
            dependsOnEventId: siege.Id, dependsOnOffsetDays: 5);

        var dto = await timelineRpc.Get();
        var events = dto.Groups.SelectMany(g => g.Events).ToArray();

        var siegeEvent = Assert.Single(events, e => e.Title == "Siege");
        Assert.NotNull(siegeEvent.SortDate);
        Assert.StartsWith("ord:", siegeEvent.SortDate);
        Assert.NotNull(siegeEvent.SortEndDate);
        Assert.StartsWith("ord:", siegeEvent.SortEndDate);

        var aftermathEvent = Assert.Single(events, e => e.Title == "Aftermath");
        Assert.Equal("-499.1.3", aftermathEvent.DateStr);

        var unreadable = Assert.Single(events, e => e.Title == "Unreadable");
        Assert.Null(unreadable.SortDate);
    }

    // ── Bug 5: ProjectRpc.SetSceneDateRangeAsync preserves StartTime/EndTime & clears on empty ──

    [Fact]
    public async Task ProjectRpc_SetSceneDateRange_PreservesTimesOnUpdateAndClearsWhenBlank()
    {
        var chapter = await _workspace.Projects.CreateChapterAsync("One");
        var scene = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Morning", "2024-01-01");
        await _workspace.Projects.SetSceneDateRangeAsync(chapter.Guid, scene.Id, new StoryDateRange
        {
            Start = "2024-01-01",
            End = "2024-01-02",
            StartTime = "08:30",
            EndTime = "17:45",
            Note = "initial"
        });

        var projectRpc = new ProjectRpc(_workspace);
        var updated = await projectRpc.SetSceneDateRangeAsync(
            chapter.Guid, scene.Id, "2024-01-05", "2024-01-06", "updated");
        Assert.Equal("2024-01-05", updated.DateStart);
        Assert.Equal("08:30", scene.DateRange!.StartTime);
        Assert.Equal("17:45", scene.DateRange.EndTime);

        var cleared = await projectRpc.SetSceneDateRangeAsync(chapter.Guid, scene.Id, " ", "", " ");
        Assert.Equal(string.Empty, cleared.DateStart);
        Assert.Null(scene.DateRange);
        Assert.Equal(string.Empty, scene.Date);

        // Creating a fresh date range from null DateRange
        var recreated = await projectRpc.SetSceneDateRangeAsync(chapter.Guid, scene.Id, "2024-02-01", "", "");
        Assert.Equal("2024-02-01", recreated.DateStart);
    }

    // ── Bug 7: CanvasRpc does not rename linked scene to blank ──

    [Fact]
    public async Task CanvasRpc_SaveAsync_BlankCardTitleDoesNotRenameLinkedSceneToEmpty()
    {
        var chapter = await _workspace.Projects.CreateChapterAsync("One");
        var canvasRpc = new CanvasRpc(_workspace);
        var board = await canvasRpc.CreateAsync("Board");
        var card = new CanvasCardDto("c1", "Original Title", "Notes", 0, 0, 200, 120, "", "", "", "");
        await canvasRpc.SaveAsync(board with { Cards = [card] });

        var promoted = (await canvasRpc.PromoteCardAsync(board.Id, "c1", chapter.Guid))!;
        var blanked = promoted with { Cards = [promoted.Cards.Single() with { Title = "" }] };
        await canvasRpc.SaveAsync(blanked, new Dictionary<string, string> { ["c1"] = "   " });

        var scene = _workspace.Projects.GetScenesForChapter(chapter.Guid).Single();
        Assert.Equal("Original Title", scene.Title);
    }

    // ── Bug 14: PlotRpc deduplicates step IDs ──

    [Fact]
    public async Task PlotRpc_SetPlotlineDetail_DeduplicatesDuplicateStepIds()
    {
        var plotRpc = new PlotRpc(_workspace);
        var created = await plotRpc.CreatePlotlineAsync("Mystery");
        var plotlineId = created.Plotlines.Single().Id;

        var grid = await plotRpc.SetPlotlineDetailAsync(
            plotlineId,
            steps:
            [
                new PlotlineStepDto("dup-id", "First clue", null, false, 0),
                new PlotlineStepDto("dup-id", "Second clue", null, false, 1),
                new PlotlineStepDto("   ", "Third clue", null, true, 2)
            ]);

        var steps = grid.Plotlines.Single().Steps;
        Assert.Equal(3, steps.Count);
        Assert.Equal("dup-id", steps[0].Id);
        Assert.NotEqual("dup-id", steps[1].Id);
        Assert.Equal(3, steps.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count());
    }

    // ── Bug 15: TimelineRpc re-applying same structure template restores deleted beats & syncs edits ──

    [Fact]
    public async Task TimelineRpc_ReapplyingSameStructureTemplate_RestoresDeletedBeatsAndSyncsTemplateEdits()
    {
        var structureRpc = new StructureRpc(_workspace);
        await structureRpc.SaveTemplateAsync(new StructureDefinitionDto(
            "custom-reapply",
            "Reapply",
            "",
            [
                new("b1", "Opening", "Desc 1", 10, "plot"),
                new("b2", "Midpoint", "Desc 2", 50, "plot"),
                new("b3", "Climax", "Desc 3", 90, "plot")
            ]));

        var timelineRpc = new TimelineRpc(_workspace);
        await timelineRpc.ApplyStructureTemplateAsync("custom-reapply");

        var events = _workspace.Projects.ProjectSettings.Timeline.ManualEvents;
        Assert.Equal(3, events.Count);
        var openingId = events.Single(e => e.Title == "Opening").Id;
        var midpointId = events.Single(e => e.Title == "Midpoint").Id;
        var climaxId = events.Single(e => e.Title == "Climax").Id;

        // Delete Midpoint and re-apply: Opening & Climax keep IDs, Midpoint is restored
        await timelineRpc.DeleteEventAsync(midpointId);
        Assert.Equal(2, _workspace.Projects.ProjectSettings.Timeline.ManualEvents.Count);

        await timelineRpc.ApplyStructureTemplateAsync("custom-reapply");
        events = _workspace.Projects.ProjectSettings.Timeline.ManualEvents;
        Assert.Equal(3, events.Count);
        Assert.Equal(openingId, events.Single(e => e.Title == "Opening").Id);
        Assert.Equal(climaxId, events.Single(e => e.Title == "Climax").Id);
        Assert.Contains(events, e => e.Title == "Midpoint");

        // Add a dependent on Climax, then edit template: update Opening, remove Climax, add Epilogue
        await timelineRpc.SaveEventAsync(null, "After Climax", "2024-01-01", "", "plot", null, dependsOnEventId: climaxId);
        await structureRpc.SaveTemplateAsync(new StructureDefinitionDto(
            "custom-reapply",
            "Reapply",
            "",
            [
                new("b1", "Opening", "Updated Desc 1", 10, "character"),
                new("b2", "Midpoint", "Desc 2", 50, "plot"),
                new("b4", "Epilogue", "Desc 4", 99, "world")
            ]));

        await timelineRpc.ApplyStructureTemplateAsync("custom-reapply");
        events = _workspace.Projects.ProjectSettings.Timeline.ManualEvents;
        Assert.Equal(openingId, events.Single(e => e.Title == "Opening").Id);
        Assert.Equal("Updated Desc 1", events.Single(e => e.Title == "Opening").Description);
        Assert.Equal("character", events.Single(e => e.Title == "Opening").CategoryId);
        Assert.DoesNotContain(events, e => e.Title == "Climax");
        Assert.Contains(events, e => e.Title == "Epilogue");
        Assert.Null(events.Single(e => e.Title == "After Climax").DependsOnEventId);
    }
}
