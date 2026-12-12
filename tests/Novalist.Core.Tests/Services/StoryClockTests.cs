using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Core.Tests.Services;

/// <summary>
/// Turning "the next morning" into a date.
///
/// Novalist stored absolute dates and nothing else, so a writer who knows a
/// scene is two hours after the last one had to invent a date or leave it blank
/// - and blank meant the scene fell out of the Calendar and the Timeline.
/// </summary>
public class StoryClockTests
{
    private static (ChapterData, SceneData) At(string id, string date)
        => (new ChapterData(), new SceneData { Id = id, Date = date });

    private static (ChapterData, SceneData) After(string id, int amount, StoryTimeUnit unit)
        => (new ChapterData(),
            new SceneData
            {
                Id = id,
                RelativeTime = new RelativeStoryTime { Amount = amount, Unit = unit }
            });

    [Fact]
    public void MidnightIsDifferentFromAnUnspecifiedTime()
    {
        var times = StoryClock.Resolve([
            At("s1", "2040-01-01 00:00"),
            After("s2", 1, StoryTimeUnit.Hours),
            After("s3", -1, StoryTimeUnit.Hours),
            At("s4", "2040-01-01")
        ]);
        Assert.Equal("2040-01-01 00:00", times[0].Iso);
        Assert.Equal("2040-01-01 00:00", times[2].StartLabel);
        Assert.Equal("2040-01-01", times[3].StartLabel);
        Assert.True(times[2].Start!.Value.IsBefore(times[1].Start!.Value));
        Assert.False(times[3].Start!.Value.IsBefore(times[1].Start!.Value));
    }

    [Fact]
    public void CustomOffsetsFollowManuscriptOrderAndPreserveTheScenesOwnRange()
    {
        var opener = new ChapterData { Guid = "first", Order = 1, Act = "Voyage" };
        var next = new ChapterData { Guid = "next", Order = 2 };
        var book = new BookData
        {
            Calendar = new InWorldCalendar { Type = InWorldCalendarType.Custom, DaysPerMonth = [30, 40] },
            Chapters = [next, opener],
            Acts = [new ActData { Name = "Voyage", DateRange = new() { Start = "0.1.1", StartTime = "00:20" } }]
        };
        var anchor = new SceneData { Id = "anchor" };
        var earlier = new SceneData
        {
            Id = "before", Order = 1, RelativeTime = new() { Amount = -1, Unit = StoryTimeUnit.Hours },
            DateRange = new() { Note = "Dusk", End = "0.1.2" }
        };
        var later = new SceneData { Id = "after", Order = 3, RelativeTime = new() { Amount = 2 } };
        var archived = new SceneData { Id = "archived", Order = 2, Date = "100.1.1", ArchivedAt = DateTime.UtcNow };
        var manifest = new ScenesManifest
        {
            Chapters = { ["first"] = [anchor], ["next"] = [later, archived, earlier] }
        };

        var times = StoryClock.InReadingOrder(book, manifest).Select(row => row.Time).ToList();
        Assert.Equal(["anchor", "before", "after"], times.Select(t => t.SceneId));
        Assert.Equal("-1.2.40 23:20 - 0.1.2", times[1].Display);
        Assert.Null(times[1].Iso);
        Assert.Equal("0.1.1 01:20", times[2].Display);
        Assert.Equal("Dusk", StoryClock.RangeFor(book, manifest, next, earlier)!.Note);
        Assert.Equal("0.1.1", StoryClock.RangeFor(book, manifest, opener, anchor)!.Start);
        Assert.Equal("", earlier.DateRange.Start);
    }

    [Theory]
    [InlineData("1.2.1")]
    [InlineData("9223372036854775808.1.1")]
    public void InvalidCustomDatesDoNotInventGregorianAnchors(string date)
    {
        var book = new BookData { Calendar = new() { Type = InWorldCalendarType.Custom, DaysPerMonth = [30] } };
        var clock = new StoryClock(book);
        var time = clock.ResolveNext(new ChapterData(), new SceneData { Date = date });
        Assert.Null(time.Start);
        Assert.Equal(date, time.Display);
    }

    [Theory]
    [InlineData("0001-01-01", -1)]
    [InlineData("9999-12-31", 1)]
    [InlineData("2040-01-01", int.MaxValue)]
    public void OffsetsOutsideGregorianBoundsStayUnplaced(string anchor, int weeks)
    {
        var times = StoryClock.Resolve([At("anchor", anchor), After("out", weeks, StoryTimeUnit.Weeks)]);
        Assert.Null(times[1].Start);
        Assert.False(times[1].Derived);
    }

    [Fact]
    public void RangeStartRollsForwardThroughMidnightAndAnchorChangesRecomputeWithoutWritingDates()
    {
        var range = new StoryDateRange { Start = "2040-02-28", StartTime = "23:30", End = "2040-03-02" };
        var anchor = new SceneData { DateRange = range };
        var relative = After("relative", 1, StoryTimeUnit.Hours);
        var scenes = new[] { (new ChapterData(), anchor), relative };
        Assert.Equal("2040-02-29 00:30", StoryClock.Resolve(scenes)[1].Iso);
        range.Start = "2040-03-01";
        Assert.Equal("2040-03-02 00:30", StoryClock.Resolve(scenes)[1].Iso);
        Assert.Null(relative.Item2.DateRange);
    }

    [Fact]
    public void ExplicitUnparseableDateIsNeverReplacedByAnOffset()
    {
        var relative = After("s2", 1, StoryTimeUnit.Days);
        relative.Item2.Date = "After the storms";
        var scene = StoryClock.Resolve([At("s1", "2040-01-01"), relative])[1];
        Assert.Equal("After the storms", scene.Display);
        Assert.Null(scene.Iso);
        Assert.False(scene.Derived);
    }

    [Fact]
    public void ARelativeSceneIsPlacedAfterTheOneBeforeIt()
    {
        var resolved = StoryClock.Resolve([
            At("s1", "1043-03-01"),
            After("s2", 2, StoryTimeUnit.Hours),
            After("s3", 1, StoryTimeUnit.Days)
        ]);

        Assert.Equal("1043-03-01", resolved[0].Iso);
        Assert.Equal("1043-03-01 02:00", resolved[1].Iso);
        // Offsets accumulate: the third is a day after the second, not after
        // the anchor - which is how a writer means it.
        Assert.Equal("1043-03-02 02:00", resolved[2].Iso);
    }

    [Fact]
    public void ADateTheWriterTypedReAnchorsTheClock()
    {
        var resolved = StoryClock.Resolve([
            At("s1", "1043-03-01"),
            After("s2", 5, StoryTimeUnit.Days),
            At("s3", "1043-06-01"),
            After("s4", 1, StoryTimeUnit.Days)
        ]);

        // Relative time is for the gaps, never an override.
        Assert.Equal("1043-06-01", resolved[2].Iso);
        Assert.Equal("1043-06-02", resolved[3].Iso);
        Assert.False(resolved[2].Derived);
        Assert.True(resolved[3].Derived);
    }

    [Fact]
    public void ScenesBeforeTheFirstRealDateStayUnanchored()
    {
        var resolved = StoryClock.Resolve([
            After("s1", 2, StoryTimeUnit.Hours),
            At("s2", "1043-03-01")
        ]);

        // A book whose first date arrives in chapter nine has eight chapters
        // with no answer; hanging them off an invented epoch would put every
        // one of them on the wrong day.
        Assert.Null(resolved[0].Iso);
        Assert.False(resolved[0].Derived);
        Assert.Equal("1043-03-01", resolved[1].Iso);
    }

    [Fact]
    public void ANegativeOffsetIsACutBack()
    {
        var resolved = StoryClock.Resolve([
            At("s1", "1043-03-01 12:00"),
            After("s2", -3, StoryTimeUnit.Hours)
        ]);

        // A scene can be an hour before the one printed ahead of it. That is
        // what a cut-back is, and forbidding it would forbid the technique.
        Assert.Equal("1043-03-01 09:00", resolved[1].Iso);
    }

    [Fact]
    public void AChapterDateAnchorsTheScenesInsideIt()
    {
        var chapter = new ChapterData { Date = "1043-03-01" };
        var resolved = StoryClock.Resolve([
            (chapter, new SceneData { Id = "s1" }),
            (chapter, new SceneData
            {
                Id = "s2",
                RelativeTime = new RelativeStoryTime { Amount = 1, Unit = StoryTimeUnit.Days }
            })
        ]);

        Assert.Equal("1043-03-01", resolved[0].Iso);
        Assert.Equal("1043-03-02", resolved[1].Iso);
    }

    [Fact]
    public void ASceneWithNothingSaidAboutItStaysThatWay()
    {
        var resolved = StoryClock.Resolve([(new ChapterData(), new SceneData { Id = "s1" })]);

        Assert.Null(Assert.Single(resolved).Iso);
        Assert.Equal(string.Empty, resolved[0].Display);
    }

    [Fact]
    public void AWholeDayOffsetDoesNotClaimMidnight()
    {
        var resolved = StoryClock.Resolve([
            At("s1", "1043-03-01"),
            After("s2", 1, StoryTimeUnit.Weeks)
        ]);

        // A scene a week after another has a date, not a time.
        Assert.Equal("1043-03-08", resolved[1].Iso);
    }

    [Theory]
    [InlineData(2, StoryTimeUnit.Hours, "2 hours later")]
    [InlineData(1, StoryTimeUnit.Days, "1 day later")]
    [InlineData(-3, StoryTimeUnit.Minutes, "3 minutes earlier")]
    [InlineData(1, StoryTimeUnit.Weeks, "1 week later")]
    public void AnOffsetReadsAsAPhrase(int amount, StoryTimeUnit unit, string expected)
        => Assert.Equal(
            expected,
            StoryClock.Describe(new RelativeStoryTime { Amount = amount, Unit = unit }));

    [Fact]
    public void NoOffsetHasNoPhrase()
    {
        Assert.Equal(string.Empty, StoryClock.Describe(null));
        Assert.Equal(string.Empty, StoryClock.Describe(new RelativeStoryTime { Amount = 0 }));
    }

    [Theory]
    [InlineData(90, StoryTimeUnit.Minutes, 90)]
    [InlineData(2, StoryTimeUnit.Hours, 120)]
    [InlineData(1, StoryTimeUnit.Days, 1440)]
    [InlineData(1, StoryTimeUnit.Weeks, 10080)]
    public void EveryUnitConvertsToMinutes(int amount, StoryTimeUnit unit, int expected)
        => Assert.Equal(
            expected, new RelativeStoryTime { Amount = amount, Unit = unit }.TotalMinutes);

    [Fact]
    public void ADateNoGregorianParserCanReadLeavesTheSceneUnanchored()
    {
        // A book on its own calendar writes something no Gregorian parser
        // reads. Better unanchored than placed on a date nobody meant.
        var resolved = StoryClock.Resolve([
            (new ChapterData { Date = "Third moon, Year of the Gull" },
             new SceneData { Id = "s1" }),
            (new ChapterData(), new SceneData
            {
                Id = "s2",
                RelativeTime = new RelativeStoryTime { Amount = 1, Unit = StoryTimeUnit.Days }
            })
        ]);

        Assert.Null(resolved[0].Iso);
        // And the display still shows what the writer wrote, because that is
        // the only thing anybody can read it as.
        Assert.Equal("Third moon, Year of the Gull", resolved[0].Display);
        // The offset has nothing to be relative to, so it stays unanchored too.
        Assert.Null(resolved[1].Iso);
    }

}
