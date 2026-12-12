using System.Globalization;
using Novalist.Core.Services;
using Novalist.Core.Models;
using StreamJsonRpc;

namespace Novalist.Backend.Rpc;

/// <summary>Story calendar: scene events resolved using the active book’s calendar.</summary>
public sealed class CalendarRpc
{
    private readonly Workspace _workspace;

    public CalendarRpc(Workspace workspace)
    {
        _workspace = workspace;
    }

    /// <summary>
    /// The book's calendar configuration. Returns Gregorian defaults when the
    /// book has never been configured, so the editor always has something to
    /// show rather than a null to special-case.
    /// </summary>
    [JsonRpcMethod("calendar/getConfig")]
    public CalendarConfigDto GetConfig()
    {
        var calendar = _workspace.Projects.ActiveBook?.Calendar ?? new Core.Models.InWorldCalendar();
        return new CalendarConfigDto(
            calendar.Type.ToString(),
            calendar.YearLabel,
            calendar.MonthNames.ToArray(),
            calendar.DaysPerMonth.ToArray(),
            calendar.WeekdayNames.ToArray(),
            calendar.CustomYearLength,
            [.. calendar.Eras.Select(e => new CalendarEraDto(e.Name, e.StartYear, e.CountsDown))]);
    }

    /// <summary>
    /// Replaces the book's calendar. Month names and their day counts are
    /// zipped to the shorter of the two, so a half-finished edit can never
    /// produce a calendar whose months and lengths disagree.
    /// </summary>
    [JsonRpcMethod("calendar/setConfig")]
    public async Task<CalendarConfigDto> SetConfigAsync(
        string type, string yearLabel, string[] monthNames, int[] daysPerMonth,
        string[] weekdayNames, CalendarEraDto[]? eras = null)
    {
        var book = _workspace.Projects.ActiveBook
            ?? throw new InvalidOperationException("No project open.");

        var months = new List<string>();
        var days = new List<int>();
        foreach (var (monthName, length) in (monthNames ?? []).Zip(daysPerMonth ?? []))
        {
            var name = (monthName ?? string.Empty).Trim();
            if (name.Length == 0)
                continue;

            months.Add(name);
            // A month of zero or negative days would make year length arithmetic
            // meaningless; one day is the smallest month that can exist.
            days.Add(Math.Max(1, length));
        }

        book.Calendar = new Core.Models.InWorldCalendar
        {
            Type = string.Equals(type, "Custom", StringComparison.OrdinalIgnoreCase)
                ? Core.Models.InWorldCalendarType.Custom
                : Core.Models.InWorldCalendarType.Gregorian,
            YearLabel = (yearLabel ?? string.Empty).Trim(),
            MonthNames = months,
            DaysPerMonth = days,
            WeekdayNames = (weekdayNames ?? [])
                .Select(w => (w ?? string.Empty).Trim())
                .Where(w => w.Length > 0)
                .ToList(),
            // An era with no name cannot label anything, and two eras starting
            // in the same year would make a date's era ambiguous.
            Eras = [.. (eras ?? [])
                .Select(e => string.IsNullOrWhiteSpace(e.Name) ? null : new Core.Models.CalendarEra
                {
                    Name = e.Name.Trim(),
                    StartYear = e.StartYear,
                    CountsDown = e.CountsDown
                })
                .OfType<Core.Models.CalendarEra>()
                .GroupBy(e => e.StartYear)
                .Select(g => g.First())
                .OrderBy(e => e.StartYear)]
        };

        await _workspace.Projects.SaveProjectAsync();
        return GetConfig();
    }

    [JsonRpcMethod("calendar/get")]
    public CalendarEventDto[] Get(string fromIso, string toIso)
    {
        var projects = _workspace.Projects;
        var book = projects.ActiveBook ?? throw new InvalidOperationException("No project open.");
        var manifest = projects.ScenesManifest;
        var custom = book.Calendar?.Type == InWorldCalendarType.Custom;
        var calendar = new InWorldCalendarService();
        long? ParseScene(string? value) => custom
            ? calendar.Parse(value, book.Calendar)
            : TryParseDate(value, out var date) ? date.Date.Ticks / TimeSpan.TicksPerDay : null;
        var from = custom
            ? calendar.Parse(fromIso, book.Calendar) ?? throw new FormatException("Invalid calendar date.")
            : ParseIso(fromIso).Ticks / TimeSpan.TicksPerDay;
        var to = custom
            ? calendar.Parse(toIso, book.Calendar) ?? throw new FormatException("Invalid calendar date.")
            : ParseIso(toIso).Ticks / TimeSpan.TicksPerDay;

        var events = new List<CalendarEventDto>();
        foreach (var (chapter, scene, time) in StoryClock.InReadingOrder(book, manifest))
        {
            if (time.Start is not { } point || time.Range is not { } range) continue;
            var start = point.Day;
            // A relative start can move past a fixed end when the anchor changes.
            // Still show the start and leave the author's end untouched.
            var end = Math.Max(start, ParseScene(range.End) ?? start);
            var startTime = point.Time?.ToTimeSpan() ?? ParseTime(range.StartTime);
            var endTime = ParseTime(range.EndTime);

            for (var day = Math.Max(start, from); day <= Math.Min(end, to); day++)
            {
                events.Add(new CalendarEventDto(
                    custom
                        ? calendar.AddDays(range.Start, day - start, book.Calendar)
                        : DateOnly.FromDayNumber((int)day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    chapter.Guid,
                    scene.Id,
                    scene.Title,
                    chapter.Title,
                    scene.Synopsis,
                    string.IsNullOrWhiteSpace(range.Note) ? null : range.Note,
                    startTime == null,
                    startTime?.Hours ?? 0,
                    startTime?.Minutes ?? 0,
                    endTime?.Hours ?? 0,
                    endTime?.Minutes ?? 0));
                if (day == long.MaxValue) break;
            }
        }
        return events.ToArray();
    }

    [JsonRpcMethod("calendar/reschedule")]
    public async Task RescheduleAsync(string chapterGuid, string sceneId, string dateIso)
    {
        var (chapter, scene) = _workspace.ResolveScene(chapterGuid, sceneId);
        var book = _workspace.Projects.ActiveBook ?? throw new InvalidOperationException("No active book.");
        var calendar = new InWorldCalendarService();
        var range = StoryClock.RangeFor(book, _workspace.Projects.ScenesManifest, chapter, scene)?.Clone()
            ?? new StoryDateRange();
        if (book.Calendar?.Type == InWorldCalendarType.Custom)
        {
            var shift = calendar.DiffDays(range.Start, dateIso, book.Calendar);
            range.End = shift is { } days ? calendar.AddDays(range.End, days, book.Calendar) : string.Empty;
        }
        else if (TryParseDate(range.Start, out var start) && TryParseDate(dateIso, out var target)
                 && TryParseDate(range.End, out var end))
        {
            range.End = end.AddDays((target.Date - start.Date).Days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        range.Start = dateIso;
        await _workspace.Projects.SetSceneDateRangeAsync(chapterGuid, sceneId, range);
    }

    [JsonRpcMethod("calendar/getAnchor")]
    public string? GetAnchor()
    {
        var saved = _workspace.Projects.ProjectSettings.CalendarAnchor;
        var book = _workspace.Projects.ActiveBook;
        if (book?.Calendar?.Type != InWorldCalendarType.Custom) return saved;
        var calendar = new InWorldCalendarService();
        if (calendar.Parse(saved, book.Calendar) != null) return saved;

        return GetStoryStart() ?? "0.1.1";
    }

    /// <summary>The earliest date displayed by the calendar, including inherited dates.</summary>
    [JsonRpcMethod("calendar/getStoryStart")]
    public string? GetStoryStart()
    {
        var book = _workspace.Projects.ActiveBook;
        if (book == null) return null;
        long? earliest = null;
        string? result = null;
        foreach (var (_, _, time) in StoryClock.InReadingOrder(book, _workspace.Projects.ScenesManifest))
        {
            if (time.Start is not { } point || earliest <= point.Day) continue;
            earliest = point.Day;
            result = book.Calendar?.Type == InWorldCalendarType.Custom
                ? time.Range!.Start.Trim()
                : DateOnly.FromDayNumber((int)point.Day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        return result;
    }

    [JsonRpcMethod("calendar/setAnchor")]
    public async Task SetAnchorAsync(string anchorIso)
    {
        _workspace.Projects.ProjectSettings.CalendarAnchor = anchorIso;
        await _workspace.Projects.SaveProjectSettingsAsync();
    }

    private static DateTime ParseIso(string iso) =>
        DateTime.ParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static bool TryParseDate(string? value, out DateTime date)
    {
        var parsed = TimelineDependencies.Parse(value);
        date = parsed.GetValueOrDefault();
        return parsed.HasValue;
    }

    internal static TimeSpan? ParseTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var formats = new[] { @"hh\:mm", @"h\:mm", @"hh\:mm\:ss" };
        if (TimeSpan.TryParseExact(value.Trim(), formats, CultureInfo.InvariantCulture, out var exact))
            return exact;
        return TimeSpan.TryParse(value.Trim(), CultureInfo.InvariantCulture, out var loose) ? loose : null;
    }
}

public sealed record CalendarEventDto(
    string Date,
    string ChapterGuid,
    string SceneId,
    string Title,
    string ChapterTitle,
    string? Synopsis,
    string? Note,
    bool AllDay,
    int StartHour,
    int StartMinute,
    int EndHour,
    int EndMinute);

/// <summary>A named stretch of years in the book's reckoning.</summary>
public sealed record CalendarEraDto(string? Name, long StartYear, bool CountsDown);

public sealed record CalendarConfigDto(
    string Type,
    string YearLabel,
    string[] MonthNames,
    int[] DaysPerMonth,
    string[] WeekdayNames,
    int YearLength,
    CalendarEraDto[] Eras);
