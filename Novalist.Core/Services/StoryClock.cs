using System.Globalization;
using Novalist.Core.Models;
using Novalist.Core.Utilities;

namespace Novalist.Core.Services;

/// <summary>One scene's place in story time, after the relative offsets resolve.</summary>
public sealed record ResolvedSceneTime(
    string SceneId,
    /// <summary>The date as it should be shown, or empty when nothing anchors it.</summary>
    string Display,
    /// <summary>Sortable ISO date, or null when nothing anchors it.</summary>
    string? Iso,
    /// <summary>True when this came from a relative offset rather than a date
    /// the writer typed. The UI shows the two differently: one is a statement,
    /// the other is arithmetic.</summary>
    bool Derived)
{
    public StoryDateRange? Range { get; init; }
    public StoryMoment? Start { get; init; }

    /// <summary>The start only, including an explicit or derived time even at midnight.</summary>
    public string StartLabel => Start?.Time is { } time && !string.IsNullOrWhiteSpace(Range?.StartTime)
        ? FormattableString.Invariant($"{Range.Start} {time:HH:mm}") : Range?.Start ?? string.Empty;
}

/// <summary>A day in this book's calendar. Unspecified time does not imply midnight.</summary>
public readonly record struct StoryMoment(long Day, TimeOnly? Time)
{
    public static StoryMoment FromGregorian(DateTime date, bool explicitTime = false) =>
        new(DateOnly.FromDateTime(date).DayNumber,
            explicitTime || date.TimeOfDay != TimeSpan.Zero ? TimeOnly.FromDateTime(date) : null);

    public bool IsBefore(StoryMoment other) => Day < other.Day || Day == other.Day && Time < other.Time;
}

/// <summary>
/// Turns "the next morning" into a date.
///
/// Novalist stored absolute dates and nothing else, so a writer who knows a
/// scene is two hours after the last one - and neither knows nor cares which day
/// - had to invent a date or leave it blank. Blank meant the scene fell out of
/// the Calendar and the Timeline, which is how a whole book ends up undated.
///
/// The walk is one pass in reading order. Every scene with a date of its own
/// re-anchors the clock; a scene with only an offset is placed relative to
/// wherever the clock currently is. Scenes before the first real date stay
/// unanchored rather than being hung off an invented epoch, because a book whose
/// first date arrives in chapter nine has eight chapters with no answer and
/// pretending otherwise would put them all on the wrong day.
/// </summary>
public sealed class StoryClock(BookData? book = null)
{
    private readonly InWorldCalendar? custom = book?.Calendar is { Type: InWorldCalendarType.Custom } calendar
        ? calendar : null;
    private readonly InWorldCalendarService calendars = new();
    private StoryMoment? anchor;
    private string anchorDate = string.Empty;

    public static IReadOnlyList<ResolvedSceneTime> Resolve(
        IEnumerable<(ChapterData Chapter, SceneData Scene)> scenes)
    {
        var clock = new StoryClock();
        return [.. scenes.Select(s => clock.ResolveNext(s.Chapter, s.Scene))];
    }

    /// <summary>Read live scenes in manuscript order, including those without a date.</summary>
    public static IEnumerable<(ChapterData Chapter, SceneData Scene, ResolvedSceneTime Time)> InReadingOrder(
        BookData book, ScenesManifest? manifest)
    {
        var clock = new StoryClock(book);
        foreach (var chapter in book.Chapters.OrderBy(c => c.Order))
        {
            var scenes = manifest?.Chapters.GetValueOrDefault(chapter.Guid) ?? [];
            foreach (var scene in scenes.Where(s => s.ArchivedAt == null).OrderBy(s => s.Order))
                yield return (chapter, scene, clock.ResolveNext(chapter, scene));
        }
    }

    /// <summary>Only relative scenes need to walk the preceding manuscript.</summary>
    public static StoryDateRange? RangeFor(BookData book, ScenesManifest? manifest, ChapterData chapter, SceneData scene)
    {
        if (scene.RelativeTime is { Amount: not 0 } && scene.ArchivedAt == null)
            return InReadingOrder(book, manifest).First(row => row.Scene == scene).Time.Range;
        return StoryDateResolver.Resolve(scene, chapter, book.Acts);
    }

    /// <summary>Call once per non-archived scene, in reading order, with a fresh clock per pass.</summary>
    public ResolvedSceneTime ResolveNext(ChapterData chapter, SceneData scene)
    {
        var range = StoryDateResolver.Resolve(scene, chapter, book?.Acts);
        var derived = false;
        if (anchor is { } previous && scene.RelativeTime is { Amount: not 0 } offset
            && string.IsNullOrWhiteSpace(scene.DateRange?.Start) && string.IsNullOrWhiteSpace(scene.Date))
        {
            // Relative timing takes precedence over an inherited range. Only the
            // scene's own notes/end may follow it. Never edit a stored range.
            range = Shift(previous, offset, scene.DateRange);
            derived = range != null;
        }

        var start = ParseStart(range);
        if (start is { } moment)
        {
            anchor = moment;
            anchorDate = range!.Start;
        }
        var display = range == null ? string.Empty : StoryDateFormatter.FormatRange(range);
        string? iso = custom == null && start is { } point
            ? Iso(point)
            : null;
        return new ResolvedSceneTime(scene.Id, display, iso, derived) { Range = range, Start = start };
    }

    private StoryMoment? ParseStart(StoryDateRange? range)
    {
        if (string.IsNullOrWhiteSpace(range?.Start)) return null;
        StoryMoment start;
        if (custom != null)
        {
            if (calendars.Parse(range.Start, custom) is not { } day) return null;
            start = new StoryMoment(day, null);
        }
        else
        {
            if (TimelineDependencies.Parse(range.Start) is not { } date) return null;
            start = StoryMoment.FromGregorian(date, range.Start.Contains(':'));
        }
        return TimeOnly.TryParse(range.StartTime, CultureInfo.InvariantCulture, out var time)
            ? start with { Time = time } : start;
    }

    private StoryDateRange? Shift(StoryMoment previous, RelativeStoryTime offset, StoryDateRange? own)
    {
        const int minutesPerDay = 24 * 60;
        var minutes = (previous.Time?.Ticks ?? 0) / TimeSpan.TicksPerMinute + offset.TotalMinutes;
        var (days, minute) = Math.DivRem(minutes, minutesPerDay);
        if (minute < 0) { days--; minute += minutesPerDay; }
        var target = (Int128)previous.Day + days;
        if (target < long.MinValue || target > long.MaxValue) return null;
        var range = own?.Clone() ?? new StoryDateRange();
        if (custom != null)
            range.Start = calendars.AddDays(anchorDate, days, custom);
        else
        {
            if (target < 0 || target > DateOnly.MaxValue.DayNumber) return null;
            range.Start = DateOnly.FromDayNumber((int)target).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        var timed = previous.Time != null || minute != 0 || offset.Unit is StoryTimeUnit.Minutes or StoryTimeUnit.Hours;
        range.StartTime = timed ? FormattableString.Invariant($"{minute / 60:00}:{minute % 60:00}") : string.Empty;
        return range;
    }

    /// <summary>
    /// A phrase for an offset - "2 hours later", "the next day" - built from the
    /// unit rather than from a formatted duration, because "1 days later" reads
    /// like a bug and is the first thing anybody notices.
    /// </summary>
    public static string Describe(RelativeStoryTime? offset)
    {
        if (offset == null || offset.Amount == 0) return string.Empty;

        var amount = Math.Abs((long)offset.Amount);
        var unit = offset.Unit switch
        {
            StoryTimeUnit.Minutes => amount == 1 ? "minute" : "minutes",
            StoryTimeUnit.Hours => amount == 1 ? "hour" : "hours",
            StoryTimeUnit.Days => amount == 1 ? "day" : "days",
            _ => amount == 1 ? "week" : "weeks"
        };
        return offset.Amount > 0
            ? $"{amount} {unit} later"
            : $"{amount} {unit} earlier";
    }

    private static string Iso(StoryMoment point)
    {
        var date = DateOnly.FromDayNumber((int)point.Day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return point.Time is { } time ? FormattableString.Invariant($"{date} {time:HH:mm}") : date;
    }
}
