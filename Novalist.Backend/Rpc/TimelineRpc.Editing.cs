using System.Globalization;
using Microsoft.VisualBasic.FileIO;
using System.Text.Json;
using Novalist.Core.Models;
using Novalist.Core.Services;
using StreamJsonRpc;

namespace Novalist.Backend.Rpc;

public sealed partial class TimelineRpc
{
    [JsonRpcMethod("timeline/setView")]
    public async Task SetViewAsync(string viewMode, string zoomLevel)
    {
        var timeline = _workspace.Projects.ProjectSettings.Timeline;
        timeline.ViewMode = viewMode;
        timeline.ZoomLevel = zoomLevel;
        await _workspace.Projects.SaveProjectSettingsAsync();
    }

    /// <summary>
    /// Writes a manual event.
    ///
    /// <paramref name="characters"/>, <paramref name="locations"/> and
    /// <paramref name="endDate"/> are optional so a caller written before the
    /// editor could set them keeps working. The model has held all three for a
    /// long time and only scene analysis ever filled them in, so backstory that
    /// never appears in a scene could not be attached to the people it defines,
    /// and a span could be stored but never authored.
    /// </summary>
    [JsonRpcMethod("timeline/saveEvent")]
    // aislop-ignore-next-line complexity/too-many-params -- Published JSON-RPC parameter names and ordering are part of the renderer protocol and must remain compatible.
    public async Task<TimelineDto> SaveEventAsync(
        string? id, string title, string date, string description, string categoryId,
        string? linkedChapterGuid, string[]? characters = null, string[]? locations = null,
        string? endDate = null, string[]? timelineIds = null,
        string? dependsOnEventId = null, int? dependsOnOffsetDays = null,
        string? dependsOnFrom = null, bool? dateLocked = null)
    {
        SaveManualEvent(id, title, date, description, categoryId, linkedChapterGuid, characters, locations,
            endDate, timelineIds, dependsOnEventId, dependsOnOffsetDays, dependsOnFrom, dateLocked);
        await _workspace.Projects.SaveProjectSettingsAsync();
        return await Get();
    }

    internal TimelineManualEvent SaveManualEvent(
        string? id, string title, string date, string description, string categoryId,
        string? linkedChapterGuid, string[]? characters, string[]? locations, string? endDate,
        string[]? timelineIds, string? dependsOnEventId, int? dependsOnOffsetDays, string? dependsOnFrom,
        bool? dateLocked, bool inheritActiveTimeline = true)
    {
        var timeline = _workspace.Projects.ProjectSettings.Timeline;
        var existing = id == null ? null : timeline.ManualEvents.FirstOrDefault(e => e.Id == id);
        if (existing == null)
        {
            existing = new TimelineManualEvent
            {
                Id = $"evt-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid().ToString("N")[..7]}"
            };
            timeline.ManualEvents.Add(existing);
        }
        existing.Title = title;
        // Once authored, this is the writer's event rather than a disposable
        // placeholder. Switching story structures must never erase that work.
        existing.StructureTemplateId = null;
        existing.Date = date;
        existing.Description = description;
        existing.CategoryId = categoryId;
        existing.LinkedChapterGuid = linkedChapterGuid ?? string.Empty;
        if (characters != null)
            existing.Characters = [.. characters.Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)];
        if (locations != null)
            existing.Locations = [.. locations.Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => l.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)];
        if (endDate != null) existing.EndDate = endDate.Trim();
        if (timelineIds != null)
        {
            // Only ids the project actually has: a stale one would put the event
            // on a timeline nothing can select, which is the same as losing it.
            var known = timeline.Timelines.Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
            var kept = timelineIds.Where(known.Contains).Distinct(StringComparer.Ordinal).ToList();
            existing.TimelineIds = kept.Count == 0 ? null : kept;
        }
        else if (inheritActiveTimeline && existing.TimelineIds == null && !string.IsNullOrEmpty(timeline.ActiveTimelineId))
        {
            // Written while looking at one timeline: it belongs there, or it
            // would vanish the moment it was saved.
            existing.TimelineIds = [timeline.ActiveTimelineId];
        }
        if (dependsOnEventId != null)
        {
            // Only an event that exists, and never itself: either would be a
            // dependency that can never resolve.
            var anchor = dependsOnEventId.Trim();
            existing.DependsOnEventId =
                anchor.Length > 0
                && !string.Equals(anchor, existing.Id, StringComparison.Ordinal)
                && timeline.ManualEvents.Any(e => e.Id == anchor)
                    ? anchor
                    : null;
        }
        if (dependsOnOffsetDays.HasValue) existing.DependsOnOffsetDays = dependsOnOffsetDays.Value;
        if (dependsOnFrom != null)
        {
            existing.DependsOnFrom =
                string.Equals(dependsOnFrom, Core.Services.TimelineDependencies.FromEnd,
                    StringComparison.OrdinalIgnoreCase)
                    ? Core.Services.TimelineDependencies.FromEnd
                    : null;
        }
        if (dateLocked.HasValue) existing.DateLocked = dateLocked.Value;

        // Moving one date moves everything downstream of it. Doing this on
        // save rather than on read means the dates on disk are the dates the
        // writer would see, so an export or an extension reading the file
        // gets the same chronology the timeline shows.
        Core.Services.TimelineDependencies.Resolve(
            timeline.ManualEvents, _workspace.Projects.ActiveBook?.Calendar);
        return existing;
    }

    /// <summary>
    /// Adds a timeline and returns the view. A project starts with one; a second
    /// is what separates backstory from the manuscript's own dates.
    /// </summary>
    [JsonRpcMethod("timeline/addTimeline")]
    public async Task<TimelineDto> AddTimelineAsync(string name)
    {
        AddTimeline(name);
        await _workspace.Projects.SaveProjectSettingsAsync();
        return await Get();
    }

    internal TimelineTrack AddTimeline(string name)
    {
        var track = new TimelineTrack
        {
            Id = $"tl-{Guid.NewGuid().ToString("N")[..8]}",
            Name = string.IsNullOrWhiteSpace(name) ? "Timeline" : name.Trim()
        };
        _workspace.Projects.ProjectSettings.Timeline.Timelines.Add(track);
        return track;
    }

    /// <summary>Renames a timeline. An unknown id changes nothing.</summary>
    [JsonRpcMethod("timeline/renameTimeline")]
    public async Task<TimelineDto> RenameTimelineAsync(string timelineId, string name)
    {
        var track = _workspace.Projects.ProjectSettings.Timeline.Timelines
            .FirstOrDefault(l => l.Id == timelineId);
        if (track != null && !string.IsNullOrWhiteSpace(name))
        {
            track.Name = name.Trim();
            await _workspace.Projects.SaveProjectSettingsAsync();
        }
        return await Get();
    }

    [JsonRpcMethod("timeline/deleteTimeline")]
    public async Task<TimelineDto> DeleteTimelineAsync(string timelineId, string disposition, string? targetTimelineId = null)
    {
        if (RemoveTimeline(timelineId, disposition, targetTimelineId))
            await _workspace.Projects.SaveProjectSettingsAsync();
        return await Get();
    }

    internal bool RemoveTimeline(string timelineId, string disposition, string? targetTimelineId)
    {
        var timeline = _workspace.Projects.ProjectSettings.Timeline;
        if (timeline.Timelines.Count < 2 || !timeline.Timelines.Any(t => t.Id == timelineId))
            return false;
        if (disposition != "move" && disposition != "delete" && disposition != "orphan")
            throw new ArgumentException("Choose what to do with the timeline's events.");

        TimelineTrack? target = null;
        if (disposition == "move")
            target = timeline.Timelines.FirstOrDefault(t => t.Id == targetTimelineId && t.Id != timelineId)
                ?? throw new ArgumentException("Choose another timeline.");
        else if (disposition == "orphan")
        {
            target = new TimelineTrack { Id = $"tl-{Guid.NewGuid().ToString("N")[..8]}", Name = "Orphaned" };
            timeline.Timelines.Add(target);
        }

        var affected = timeline.ManualEvents.Where(e => OnTimeline(e, timeline, timelineId)).ToList();
        if (disposition == "delete")
        {
            var removed = affected.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            timeline.ManualEvents.RemoveAll(e => removed.Contains(e.Id));
            foreach (var ev in timeline.ManualEvents.Where(e => e.DependsOnEventId != null && removed.Contains(e.DependsOnEventId)))
                ev.DependsOnEventId = null;
        }
        else
        {
            foreach (var ev in affected)
            {
                ev.TimelineIds ??= [];
                ev.TimelineIds.RemoveAll(id => id == timelineId);
                if (!ev.TimelineIds.Contains(target!.Id)) ev.TimelineIds.Add(target.Id);
            }
        }
        timeline.Timelines.RemoveAll(t => t.Id == timelineId);
        if (timeline.ActiveTimelineId == timelineId) timeline.ActiveTimelineId = string.Empty;
        return true;
    }

    [JsonRpcMethod("timeline/importOutline")]
    public async Task<TimelineDto> ImportTimelineOutlineAsync(string path)
    {
        using var reader = File.OpenText(path);
        ImportTimelineOutline(reader);
        await _workspace.Projects.SaveProjectSettingsAsync();
        return await Get();
    }

    internal int ImportTimelineOutline(TextReader reader)
    {
        using var parser = new TextFieldParser(reader) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        parser.SetDelimiters(",");
        string[] required = ["Name", "Date", "Ends", "Pin this date", "Timeline name", "Who Was There", "Where", "Category", "Link to Chapter", "Description"];
        var header = parser.ReadFields() ?? throw new ArgumentException("The CSV file is empty.");
        var indices = header.Select((name, index) => (Name: name.Trim(), Index: index))
            .ToLookup(column => column.Name, column => column.Index, StringComparer.OrdinalIgnoreCase);
        if (required.Any(name => indices[name].Count() != 1))
            throw new ArgumentException("The CSV must contain each required outline column exactly once.");
        var columns = required.Select(name => indices[name].Single()).ToArray();

        var timeline = _workspace.Projects.ProjectSettings.Timeline;
        var chapters = _workspace.Projects.GetChaptersOrdered().ToList();
        static string[] Names(string value) => value.TrimStart().StartsWith('[')
            ? JsonSerializer.Deserialize<string[]>(value) ?? []
            : value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var rows = new List<(string[] Fields, bool Locked, string Chapter)>();
        while (!parser.EndOfData)
        {
            var fields = parser.ReadFields() ?? [];
            if (columns.Any(i => i >= fields.Length)) throw new ArgumentException("An outline row has too few columns.");
            var row = columns.Select(i => fields[i]).ToArray();
            _ = Names(row[4]);
            _ = Names(row[5]);
            _ = Names(row[6]);
            if (string.IsNullOrWhiteSpace(row[0])) throw new ArgumentException("Every outline event needs a name.");
            if (!string.IsNullOrWhiteSpace(row[3]) && !bool.TryParse(row[3], out _))
                throw new ArgumentException("Pin this date must be True or False.");
            var matches = string.IsNullOrWhiteSpace(row[8]) ? [] : chapters.Where(c =>
                string.Equals(c.Title, row[8].Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Guid, row[8].Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (!string.IsNullOrWhiteSpace(row[8]) && matches.Count != 1)
                throw new ArgumentException($"Chapter '{row[8]}' was not found or is ambiguous.");
            rows.Add((row, bool.TryParse(row[3], out var locked) && locked, matches.FirstOrDefault()?.Guid ?? ""));
        }

        foreach (var (row, locked, chapter) in rows)
        {
            var ids = new List<string>();
            foreach (var name in Names(row[4]))
            {
                var track = timeline.Timelines.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
                if (track == null)
                {
                    track = new TimelineTrack { Id = $"tl-{Guid.NewGuid().ToString("N")[..8]}", Name = name };
                    timeline.Timelines.Add(track);
                }
                if (!ids.Contains(track.Id)) ids.Add(track.Id);
            }
            var category = timeline.Categories.FirstOrDefault(c => string.Equals(c.Name, row[7].Trim(), StringComparison.OrdinalIgnoreCase) || c.Id == row[7].Trim());
            if (category == null && !string.IsNullOrWhiteSpace(row[7]))
            {
                category = new TimelineCategory { Id = $"cat-{Guid.NewGuid().ToString("N")[..8]}", Name = row[7].Trim(), Color = "#3498db" };
                timeline.Categories.Add(category);
            }
            timeline.ManualEvents.Add(new TimelineManualEvent {
                Id = $"evt-{Guid.NewGuid():N}", Title = row[0], Date = row[1], EndDate = row[2], DateLocked = locked,
                TimelineIds = ids.Count > 0 ? ids : null, Characters = [.. Names(row[5])], Locations = [.. Names(row[6])],
                CategoryId = category?.Id ?? "", LinkedChapterGuid = chapter, Description = row[9], Order = timeline.ManualEvents.Count
            });
        }
        return rows.Count;
    }

    /// <summary>Shows one timeline, or all of them with an empty id.</summary>
    [JsonRpcMethod("timeline/setActiveTimeline")]
    public async Task<TimelineDto> SetActiveTimelineAsync(string? timelineId)
    {
        var timeline = _workspace.Projects.ProjectSettings.Timeline;
        var id = timelineId ?? string.Empty;
        timeline.ActiveTimelineId =
            id.Length > 0 && timeline.Timelines.Any(l => l.Id == id) ? id : string.Empty;
        await _workspace.Projects.SaveProjectSettingsAsync();
        return await Get();
    }

    [JsonRpcMethod("timeline/deleteEvent")]
    public async Task<TimelineDto> DeleteEventAsync(string id)
    {
        DeleteEvent(id);
        await _workspace.Projects.SaveProjectSettingsAsync();
        return await Get();
    }

    internal void DeleteEvent(string id)
    {
        var timeline = _workspace.Projects.ProjectSettings.Timeline;
        timeline.ManualEvents.RemoveAll(e => e.Id == id);
        // Anything hanging off it keeps the date it has rather than pointing
        // at an anchor that is gone.
        foreach (var orphan in timeline.ManualEvents.Where(e => e.DependsOnEventId == id))
            orphan.DependsOnEventId = null;
    }

    [JsonRpcMethod("timeline/structureTemplates")]
    public StructureTemplateDto[] GetStructureTemplates() =>
        new StoryStructureService(_workspace.Projects).Available()
            .Select(t => new StructureTemplateDto(t.Id, t.DisplayName, t.Description))
            .ToArray();

    // Replace untouched placeholders, keeping authored events and manuscript
    // scenes. Legacy events have no provenance and must not be guessed at.
    [JsonRpcMethod("timeline/applyStructureTemplate")]
    public async Task<TimelineDto> ApplyStructureTemplateAsync(string templateId)
    {
        if (ApplyStructureTemplate(templateId))
            await _workspace.Projects.SaveProjectSettingsAsync();
        return await Get();
    }

    internal bool ApplyStructureTemplate(string templateId)
    {
        var template = new StoryStructureService(_workspace.Projects).Find(templateId);
        if (template == null) return false;

        var timeline = _workspace.Projects.ProjectSettings.Timeline;
        var sameTemplate = string.Equals(timeline.StructureTemplateId, template.Id, StringComparison.OrdinalIgnoreCase);
        var untouched = timeline.ManualEvents
            .Where(e => e.StructureTemplateId != null && !(e.Properties?.Count > 0))
            .ToList();

        var kept = new HashSet<string>(StringComparer.Ordinal);
        var missingBeats = new List<StoryStructureBeat>();
        if (sameTemplate)
        {
            foreach (var beat in template.Beats)
            {
                var match = untouched.FirstOrDefault(e =>
                    !kept.Contains(e.Id)
                    && string.Equals(e.Title, beat.Title, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    kept.Add(match.Id);
                    match.Title = beat.Title;
                    match.Description = beat.Description;
                    match.CategoryId = beat.CategoryId;
                }
                else
                {
                    missingBeats.Add(beat);
                }
            }
        }
        else
        {
            missingBeats.AddRange(template.Beats);
        }

        var removedIds = untouched
            .Where(e => !kept.Contains(e.Id))
            .Select(e => e.Id)
            .ToHashSet(StringComparer.Ordinal);
        timeline.ManualEvents.RemoveAll(e => removedIds.Contains(e.Id));
        foreach (var orphan in timeline.ManualEvents.Where(e => e.DependsOnEventId != null && removedIds.Contains(e.DependsOnEventId)))
            orphan.DependsOnEventId = null;

        timeline.StructureTemplateId = template.Id;
        var nextOrder = timeline.ManualEvents.Select(e => e.Order).DefaultIfEmpty(-1).Max() + 1;
        foreach (var beat in missingBeats)
        {
            timeline.ManualEvents.Add(new TimelineManualEvent
            {
                Id = $"evt-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid().ToString()[..7]}",
                Title = beat.Title,
                Description = beat.Description,
                CategoryId = beat.CategoryId,
                StructureTemplateId = template.Id,
                Order = nextOrder++
            });
        }
        return true;
    }
}
