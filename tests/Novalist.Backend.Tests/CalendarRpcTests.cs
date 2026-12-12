using Novalist.Backend;
using Novalist.Backend.Rpc;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed class CalendarRpcTests : IDisposable
{
    private readonly string _root;
    private readonly Workspace _workspace;
    private readonly CalendarRpc _rpc;

    public CalendarRpcTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nl-cal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _workspace = new Workspace(Path.Combine(_root, "settings"));
        _workspace.Projects.CreateProjectAsync(_root, "CalNovel", "Book").GetAwaiter().GetResult();
        _workspace.OpenProjectAsync(_workspace.Projects.ProjectRoot!).GetAwaiter().GetResult();
        _rpc = new CalendarRpc(_workspace);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(false, "2040-04-02")]
    [InlineData(true, "0.1.1")]
    public async Task SameDayReversalShowsBothTimesAndSortsByTime(bool custom, string date)
    {
        if (custom)
            await _rpc.SetConfigAsync("Custom", "Cycle", ["First"], [30], ["Day"]);
        var projects = _workspace.Projects;
        var chapter = await projects.CreateChapterAsync("Night");
        var after = await projects.CreateSceneAsync(chapter.Guid, "After");
        after.DateRange = new StoryDateRange { Start = date, StartTime = "01:00" };
        var before = await projects.CreateSceneAsync(chapter.Guid, "Before");
        before.RelativeTime = new RelativeStoryTime { Amount = -1, Unit = StoryTimeUnit.Hours };

        var finding = Assert.Single((await new StyleRpc(_workspace).ContinuityAsync()).Findings);
        Assert.Equal($"{date} 01:00 -> {date} 00:00", finding.Detail);
        var timeline = await new TimelineRpc(_workspace).Get();
        var scenes = Assert.Single(timeline.Groups).Events;
        Assert.Equal([$"{date} 00:00", $"{date} 01:00"], scenes.Select(e => e.DateStr));
        Assert.Equal([2, 1], scenes.Select(e => e.ReadingIndex));
        Assert.Equal(scenes[0].SortDate, scenes[1].SortDate);
        var start = Assert.Single(_rpc.Get(date, date), e => e.SceneId == before.Id);
        Assert.False(start.AllDay);
        Assert.Equal(0, start.StartHour);
        Assert.Equal($"{date} 00:00", new ScenesRpc(_workspace).GetMeta(chapter.Guid, before.Id).StoryDate);
    }

    [Fact]
    public async Task LastRepresentableDayDoesNotWrapToTheBeginningOfACustomCalendar()
    {
        const string last = "9223372036854775807.1.1";
        await _rpc.SetConfigAsync("Custom", "", ["One"], [1], ["Day"]);
        var chapter = await _workspace.Projects.CreateChapterAsync("Finale");
        var final = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Last", last);
        var after = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Beyond");
        after.RelativeTime = new RelativeStoryTime { Amount = 1, Unit = StoryTimeUnit.Days };
        Assert.Equal(last, _rpc.GetStoryStart());
        Assert.Equal(final.Id, Assert.Single(_rpc.Get(last, last)).SceneId);
    }

    [Fact]
    public async Task MovingAnAnchorPastTheWrittenEndKeepsTheDerivedStartVisible()
    {
        var projects = _workspace.Projects;
        var chapter = await projects.CreateChapterAsync("Delay");
        var anchor = await projects.CreateSceneAsync(chapter.Guid, "Anchor", "2040-03-14");
        var later = await projects.CreateSceneAsync(chapter.Guid, "Later");
        later.RelativeTime = new RelativeStoryTime { Amount = 2, Unit = StoryTimeUnit.Days };
        later.DateRange = new StoryDateRange { End = "2040-03-16" };

        Assert.Equal(later.Id, Assert.Single(_rpc.Get("2040-03-16", "2040-03-16")).SceneId);
        anchor.Date = "2040-03-15";
        var moved = Assert.Single(_rpc.Get("2040-03-16", "2040-03-18"));
        Assert.Equal(later.Id, moved.SceneId);
        Assert.Equal("2040-03-17", moved.Date);
        Assert.Equal("2040-03-16", later.DateRange.End);
        Assert.Empty(later.DateRange.Start);
    }

    [Fact]
    public async Task RelativeDatesAgreeAcrossTimelineCalendarInspectorAndContinuity()
    {
        var projects = _workspace.Projects;
        var chapter = await projects.CreateChapterAsync("Station");
        await projects.CreateSceneAsync(chapter.Guid, "Arrive");
        var talk = await projects.CreateSceneAsync(chapter.Guid, "Talk", "2040-05-10");
        var archived = await projects.CreateSceneAsync(chapter.Guid, "Archived", "2100-01-01");
        archived.ArchivedAt = DateTime.UtcNow;
        var leave = await projects.CreateSceneAsync(chapter.Guid, "Leave");
        leave.RelativeTime = new RelativeStoryTime { Amount = 2, Unit = StoryTimeUnit.Days };
        var back = await projects.CreateSceneAsync(chapter.Guid, "Return", "2040-05-11");

        var timeline = await new TimelineRpc(_workspace).Get();
        var dated = timeline.Groups.SelectMany(g => g.Events).ToList();
        Assert.Equal([talk.Id, back.Id, leave.Id], dated.Select(e => e.SceneId));
        Assert.Equal([2, 4, 3], dated.Select(e => e.ReadingIndex));
        Assert.Equal("2040-05-12", dated.Last().DateStr);
        Assert.Equal(leave.Id, Assert.Single(_rpc.Get("2040-05-12", "2040-05-12")).SceneId);
        var meta = new ScenesRpc(_workspace).GetMeta(chapter.Guid, leave.Id);
        Assert.Equal("2040-05-12", meta.StoryDate);
        Assert.Equal("2040-05-12", meta.IsoDate);
        var style = new StyleRpc(_workspace);
        var finding = Assert.Single((await style.ContinuityAsync()).Findings,
            f => f.RuleId == ContinuityGates.TimeRunsBackwards);
        Assert.Equal(back.Id, finding.SceneId);
        Assert.Equal("2040-05-12 -> 2040-05-11", finding.Detail);

        back.NarrativeMode = "Flashback";
        Assert.Empty((await style.ContinuityAsync()).Findings);
        Assert.True(string.IsNullOrEmpty(leave.Date));
        Assert.Null(leave.DateRange);
        await _rpc.RescheduleAsync(chapter.Guid, leave.Id, "2040-05-09");
        Assert.Equal(leave.Id, Assert.Single(_rpc.Get("2040-05-09", "2040-05-09")).SceneId);
        Assert.Empty(_rpc.Get("2040-05-12", "2040-05-12"));
    }

    [Theory]
    [InlineData(false, "2040-01-01", "2039-12-31", "2040-01-02")]
    [InlineData(true, "0.1.1", "-1.2.40", "0.1.2")]
    public async Task RelativeDatesUseTheBookCalendarAndActStartWithoutInheritingItsEnd(
        bool custom, string start, string prior, string end)
    {
        if (custom)
            await _rpc.SetConfigAsync("Custom", "Cycle", ["First", "Last"], [30, 40], ["Day"]);
        var projects = _workspace.Projects;
        var chapter = await projects.CreateChapterAsync("Opening");
        chapter.Act = "Act I";
        var actRange = new StoryDateRange { Start = start, StartTime = "00:15", End = end };
        projects.ActiveBook!.Acts.Add(new ActData { Name = "Act I", DateRange = actRange });
        var first = await projects.CreateSceneAsync(chapter.Guid, "Anchor");
        var next = await projects.CreateChapterAsync("Earlier");
        var earlier = await projects.CreateSceneAsync(next.Guid, "Before");
        earlier.RelativeTime = new RelativeStoryTime { Amount = -30, Unit = StoryTimeUnit.Minutes };
        var following = await projects.CreateSceneAsync(next.Guid, "After");
        following.RelativeTime = new RelativeStoryTime { Amount = 1, Unit = StoryTimeUnit.Hours };

        var inspector = new ScenesRpc(_workspace);
        Assert.Equal($"{start} 00:15 - {end}", inspector.GetMeta(chapter.Guid, first.Id).StoryDate);
        Assert.Equal($"{prior} 23:45", inspector.GetMeta(next.Guid, earlier.Id).StoryDate);
        Assert.Equal($"{start} 00:45", inspector.GetMeta(next.Guid, following.Id).StoryDate);
        Assert.Equal(prior, _rpc.GetStoryStart());
        var events = _rpc.Get(prior, end);
        var cut = Assert.Single(events, e => e.SceneId == earlier.Id);
        Assert.Equal(prior, cut.Date);
        Assert.False(cut.AllDay);
        Assert.Equal(23, cut.StartHour);
        Assert.Equal(45, cut.StartMinute);
        Assert.Equal(2, events.Count(e => e.SceneId == first.Id));
        var dated = (await new TimelineRpc(_workspace).Get()).Groups.SelectMany(g => g.Events);
        Assert.Equal([earlier.Id, first.Id, following.Id], dated.Where(e => e.Source == "scene").Select(e => e.SceneId));
        var finding = Assert.Single((await new StyleRpc(_workspace).ContinuityAsync()).Findings);
        Assert.Equal(earlier.Id, finding.SceneId);
        Assert.Equal(end, actRange.End);
    }

    [Fact]
    public async Task Get_ResolvesScenesOntoDays_WithMultiDayAndTimes()
    {
        var chapter = await _workspace.Projects.CreateChapterAsync("C");
        var single = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Single", "1043-03-05");
        var multi = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Multi");
        await _workspace.Projects.SetSceneDateRangeAsync(chapter.Guid, multi.Id, new StoryDateRange
        {
            Start = "1043-03-06",
            End = "1043-03-08",
            StartTime = "09:30",
            EndTime = "17:00",
            Note = "Council of elders"
        });
        await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Undated");

        var events = _rpc.Get("1043-03-01", "1043-03-31");

        var singleEvent = Assert.Single(events, e => e.SceneId == single.Id && e.AllDay && e.Date == "1043-03-05");
        Assert.Null(singleEvent.Note);
        var multiDays = events.Where(e => e.SceneId == multi.Id).Select(e => e.Date).ToArray();
        Assert.Equal(new[] { "1043-03-06", "1043-03-07", "1043-03-08" }, multiDays);
        var timed = events.First(e => e.SceneId == multi.Id);
        Assert.False(timed.AllDay);
        Assert.Equal(9, timed.StartHour);
        Assert.Equal(30, timed.StartMinute);
        Assert.Equal(17, timed.EndHour);
        Assert.Equal("Council of elders", timed.Note);
        Assert.DoesNotContain(events, e => e.Title == "Undated");

        Assert.Empty(_rpc.Get("1044-01-01", "1044-12-31"));
    }

    [Fact]
    public void Get_ThrowsWhenNoProjectOpen()
    {
        var noProjectRoot = Path.Combine(Path.GetTempPath(), "nl-cal-np-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(noProjectRoot);
        var workspace = new Workspace(Path.Combine(noProjectRoot, "settings"));
        var rpc = new CalendarRpc(workspace);

        Assert.Throws<InvalidOperationException>(() => rpc.Get("1043-03-01", "1043-03-31"));

        try { Directory.Delete(noProjectRoot, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Reschedule_WritesIsoDate()
    {
        var chapter = await _workspace.Projects.CreateChapterAsync("C");
        var scene = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "S", "1043-03-05");

        await _rpc.RescheduleAsync(chapter.Guid, scene.Id, "1043-04-01");

        var events = _rpc.Get("1043-04-01", "1043-04-01");
        Assert.Single(events, e => e.SceneId == scene.Id);
    }

    [Fact]
    public async Task Anchor_RoundTrips()
    {
        Assert.Null(_rpc.GetAnchor());
        await _rpc.SetAnchorAsync("1043-03-05");
        Assert.Equal("1043-03-05", _rpc.GetAnchor());
    }

    [Fact]
    public async Task CustomCalendar_ResolvesAndClipsRangesAcrossYears_AndReschedules()
    {
        await _rpc.SetConfigAsync("Custom", "Cycle", ["Rimefall", "Thaw", "Highsun"],
            [30, 30, 40], ["Firstday", "Starday"]);
        var chapter = await _workspace.Projects.CreateChapterAsync("C");
        var scene = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Crossing");
        await _workspace.Projects.SetSceneDateRangeAsync(chapter.Guid, scene.Id, new StoryDateRange
        {
            Start = "-1.3.39", End = "0.1.2", StartTime = "09:30", EndTime = "10:00", Note = "Crossing"
        });
        await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Invalid", "0.4.1");
        await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Undated");
        var events = _rpc.Get("-1.3.40", "0.1.1");
        Assert.Equal(new[] { "-1.3.40", "0.1.1" }, events.Select(e => e.Date));
        Assert.All(events, e => { Assert.Equal(scene.Id, e.SceneId); Assert.Equal(9, e.StartHour); });
        Assert.Empty(_rpc.Get("1.1.1", "1.1.2"));
        await _rpc.RescheduleAsync(chapter.Guid, scene.Id, "812.3.40");
        var moved = Assert.Single(_rpc.Get("812.3.40", "812.3.40"), e => e.SceneId == scene.Id);
        Assert.Equal(9, moved.StartHour);
        Assert.Equal(10, moved.EndHour);
        Assert.Equal("Crossing", moved.Note);
        Assert.Equal("813.1.3", scene.DateRange!.End);
        Assert.Throws<FormatException>(() => _rpc.Get("0.4.1", "0.1.1"));
        Assert.Throws<FormatException>(() => _rpc.Get("0.1.1", "0.1.31"));
    }

    [Fact]
    public async Task Reschedule_PreservesGregorianRangesBeforeYearOneHundred()
    {
        var chapter = await _workspace.Projects.CreateChapterAsync("C");
        var scene = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "S");
        await _workspace.Projects.SetSceneDateRangeAsync(chapter.Guid, scene.Id,
            new StoryDateRange { Start = "0012-02-28", End = "0012-03-01" });
        await _rpc.RescheduleAsync(chapter.Guid, scene.Id, "0012-02-29");
        Assert.Equal(new[] { "0012-02-29", "0012-03-01", "0012-03-02" },
            _rpc.Get("0012-02-01", "0012-03-31").Select(e => e.Date));
    }

    [Fact]
    public async Task CustomCalendar_AnchorUsesSavedDateOrFirstDatedScene()
    {
        await _rpc.SetConfigAsync("Custom", "", ["Rimefall"], [40], ["Starday"]);
        Assert.Equal("0.1.1", _rpc.GetAnchor());
        var chapter = await _workspace.Projects.CreateChapterAsync("C");
        await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Undated");
        await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Invalid", "bad");
        await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Dated", "-12.1.40");
        await _rpc.SetAnchorAsync("2026-09-09");
        Assert.Equal("-12.1.40", _rpc.GetAnchor());
        await _rpc.SetAnchorAsync("812.1.40");
        Assert.Equal("812.1.40", _rpc.GetAnchor());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoryStart_UsesChronologicalDatesAndInheritance_IgnoresSavedAnchor(bool custom)
    {
        if (custom)
            await _rpc.SetConfigAsync("Custom", "Cycle", ["First", "Last"], [30, 40], ["Day"]);
        Assert.Null(_rpc.GetStoryStart());
        var chapter = await _workspace.Projects.CreateChapterAsync("C");
        await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Undated");
        await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Invalid", "bad date");
        var later = custom ? "300.2.40" : "2326-03-14";
        var earlier = custom ? "-12.2.40" : "1043-03-05";
        await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Later", later);
        await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Earlier", earlier);
        var archived = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Archived",
            custom ? "-100.1.1" : "0100-01-01");
        archived.ArchivedAt = DateTime.UtcNow;
        await _rpc.SetAnchorAsync(later);
        Assert.Equal(earlier, _rpc.GetStoryStart());

        var inherited = custom ? "-20.1.1" : "1000-01-02";
        chapter.DateRange = new StoryDateRange { Start = inherited };
        Assert.Equal(inherited, _rpc.GetStoryStart());

        chapter.DateRange = null;
        chapter.Act = "Act I";
        _workspace.Projects.ActiveBook!.Acts.Add(new ActData
        {
            Name = "Act I", DateRange = new StoryDateRange { Start = inherited }
        });
        Assert.Equal(inherited, _rpc.GetStoryStart());
        Assert.Equal(later, _rpc.GetAnchor());
    }

    [Fact]
    public async Task StoryStart_IgnoresOverflowingCustomDates()
    {
        await _rpc.SetConfigAsync("Custom", "Cycle", ["First"], [30], ["Day"]);
        var chapter = await _workspace.Projects.CreateChapterAsync("C");
        foreach (var date in new[] { "9223372036854775808.1.1", "1.2147483648.1", "1.1.2147483648" })
            await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Invalid", date);
        Assert.Null(_rpc.GetStoryStart());
        var dated = await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Dated");
        dated.DateRange = new StoryDateRange { Start = "12.1.5", End = "9223372036854775808.1.1" };
        Assert.Equal("12.1.5", _rpc.GetStoryStart());
        Assert.Equal(dated.Id, Assert.Single(_rpc.Get("12.1.1", "12.1.30")).SceneId);
        var timeline = await new TimelineRpc(_workspace).Get();
        Assert.Equal(3, timeline.Groups.SelectMany(g => g.Events).Count(e => e.SortDate == null));
    }

    [Fact]
    public async Task StoryStart_NormalizesGregorianDatesForTheRenderer()
    {
        var chapter = await _workspace.Projects.CreateChapterAsync("C");
        await _workspace.Projects.CreateSceneAsync(chapter.Guid, "Scene", "March 5, 1043");
        Assert.Equal("1043-03-05", _rpc.GetStoryStart());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("09:30", 9 * 60 + 30)]
    [InlineData("9:05", 9 * 60 + 5)]
    [InlineData("garbage", null)]
    public void ParseTime_HandlesFormats(string? input, int? expectedMinutes)
    {
        var result = CalendarRpc.ParseTime(input);
        Assert.Equal(expectedMinutes, result == null ? null : (int?)result.Value.TotalMinutes);
    }

    [Fact]
    public void TryParseDate_RejectsEmptyAndGarbage()
    {
        Assert.False(CalendarRpc.TryParseDate(null, out _));
        Assert.False(CalendarRpc.TryParseDate("nope", out _));
        Assert.True(CalendarRpc.TryParseDate("1043-03-05", out var date));
        Assert.Equal(5, date.Day);
    }
}
