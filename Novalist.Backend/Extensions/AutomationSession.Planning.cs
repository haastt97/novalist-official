#if NOVALIST_IMPORT_API
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;
using Novalist.Sdk.Automation;
using Novalist.Backend.Rpc;
using Novalist.Core.Models;
using Novalist.Core.Services;

namespace Novalist.Backend.Extensions;

internal sealed partial class AutomationSession
{
    private volatile string _planningAccess = "none";

    public string PlanningAccess { get => _planningAccess; set => _planningAccess = value; }
    public bool CanReadPlanning => PlanningAccess is "read" or "write";
    public bool CanWritePlanning => PlanningAccess == "write";

    private TimelineData Timeline => _workspace.Projects.ProjectSettings.Timeline;

    public Task<TimelineCatalog> ListTimelinesAsync(CancellationToken ct)
        => ReadPlanningAsync(() => new TimelineCatalog(
            Timeline.Timelines.Select(t => new Novalist.Sdk.Automation.TimelineTrack(t.Id, t.Name)).ToArray(),
            Timeline.Categories.Select(c => new Novalist.Sdk.Automation.TimelineCategory(c.Id, c.Name, c.Color)).ToArray(),
            Timeline.StructureTemplateId, TimelineRevision()), ct);

    public Task<TimelineEventPage> ListTimelineEventsAsync(string? timelineId, int offset, int limit,
        CancellationToken ct)
        => ReadPlanningAsync(() =>
        {
            if (timelineId != null) FindTimeline(timelineId);
            var events = Timeline.ManualEvents
                .Where(e => timelineId == null || TimelineRpc.OnTimeline(e, Timeline, timelineId))
                .OrderBy(e => e.Order);
            var page = Page(events.Select(ToEvent), offset, limit);
            return new TimelineEventPage(page.Items, page.NextOffset, TimelineRevision());
        }, ct);

    public Task<TimelineEdit<Novalist.Sdk.Automation.TimelineTrack>> CreateTimelineAsync(string title, string revision, CancellationToken ct)
        => EditTimelineAsync(revision, rpc => ToTrack(rpc.AddTimeline(ValidateTimelineName(title))), ct);

    public Task<TimelineEdit<Novalist.Sdk.Automation.TimelineTrack>> RenameTimelineAsync(string id, string title, string revision,
        CancellationToken ct)
        => EditTimelineAsync(revision, _ =>
        {
            var track = FindTimeline(id);
            track.Name = ValidateTimelineName(title, id);
            return ToTrack(track);
        }, ct);

    public Task<TimelineEdit<string>> RemoveTimelineAsync(string id, string disposition, string? targetId,
        string revision, CancellationToken ct)
        => EditTimelineAsync(revision, rpc =>
        {
            FindTimeline(id);
            if (!rpc.RemoveTimeline(id, disposition, targetId))
                throw new AutomationException("A project must retain at least one timeline.");
            return id;
        }, ct);

    public Task<TimelineEdit<TimelineEvent>> SaveTimelineEventAsync(string? id, TimelineEventPatch patch,
        string revision, CancellationToken ct)
        => EditTimelineAsync(revision, rpc =>
        {
            var existing = id == null ? null : FindEvent(id);
            var title = patch.Title?.Trim() ?? existing?.Title;
            if (string.IsNullOrWhiteSpace(title))
                throw new AutomationException("Supply an event title.");
            var categoryId = patch.CategoryId ?? existing?.CategoryId ?? Timeline.Categories.FirstOrDefault()?.Id ?? "";
            if (patch.CategoryId is { Length: > 0 } && !Timeline.Categories.Any(c => c.Id == categoryId))
                throw new AutomationException("Unknown category. Use planning_list_timelines to see category IDs.");
            var chapterId = patch.LinkedChapterId ?? existing?.LinkedChapterGuid ?? "";
            if (patch.LinkedChapterId is { Length: > 0 } && !_workspace.Projects.GetChaptersOrdered()
                .Any(c => c.Guid == chapterId && c.DeletedAt == null))
                throw new AutomationException("Unknown chapter. Use list_chapters to see chapter IDs.");
            if (patch.TimelineIds != null)
                foreach (var trackId in patch.TimelineIds)
                    FindTimeline(trackId);
            ValidateEventDependency(id, patch.DependsOnEventId, patch.DependsOnFrom);
            return ToEvent(rpc.SaveManualEvent(id, title, patch.Date ?? existing?.Date ?? "",
                patch.Description ?? existing?.Description ?? "", categoryId, chapterId,
                patch.Characters, patch.Locations, patch.EndDate, patch.TimelineIds,
                patch.DependsOnEventId, patch.DependsOnOffsetDays, patch.DependsOnFrom, patch.DateLocked,
                inheritActiveTimeline: false));
        }, ct);

    public Task<TimelineEdit<string>> DeleteTimelineEventAsync(string id, string revision, CancellationToken ct)
        => EditTimelineAsync(revision, rpc =>
        {
            FindEvent(id);
            rpc.DeleteEvent(id);
            return id;
        }, ct);

    public Task<ItemPage<TimelineTemplate>> ListTimelineTemplatesAsync(int offset, int limit, CancellationToken ct)
        => ReadPlanningAsync(() => Page(new TimelineRpc(_workspace).GetStructureTemplates()
            .Select(t => new TimelineTemplate(t.Id, t.DisplayName, t.Description)), offset, limit), ct);

    public Task<TimelineEdit<string>> ApplyTimelineTemplateAsync(string id, string revision, CancellationToken ct)
        => EditTimelineAsync(revision, rpc => rpc.ApplyStructureTemplate(id)
            ? id : throw new AutomationException("Unknown template. Use planning_list_timeline_templates."), ct);

    public Task<TimelineEdit<int>> ImportTimelineOutlineAsync(string csv, string revision, CancellationToken ct)
        => EditTimelineAsync(revision, rpc =>
        {
            using var reader = new StringReader(csv.TrimStart('\uFEFF'));
            return rpc.ImportTimelineOutline(reader);
        }, ct);

    public Task<TextPage> ExportTimelineOutlineAsync(int offset, int limit, CancellationToken ct)
        => ReadPlanningAsync(() => Slice(new ExportService(_workspace.Projects).BuildTimelineOutline(), offset, limit), ct);

    public Task<BookPremise> GetPremiseAsync(CancellationToken ct)
        => ReadPlanningAsync(() =>
        {
            var book = new PremiseRpc(_workspace).Get();
            return new BookPremise(book.Logline, book.Paragraph,
                book.Acts.Select(a => new PremiseAct(a.Act, a.Summary)).ToArray(),
                new PremisePitch(book.Pitch.Genre, book.Pitch.Audience, book.Pitch.Comparables,
                    book.Pitch.Setting, book.Pitch.Blurb, book.Pitch.Synopsis),
                new NarrativeVoice(book.Voice.NarrativePerson, book.Voice.Tense));
        }, ct);

    public Task<ItemPage<Plotline>> ListPlotlinesAsync(int offset, int limit, CancellationToken ct)
        => ReadPlanningAsync(() => Page(new PlotlineService(_workspace.Projects).GetPlotlines()
            .Select(p => new Plotline(p.Id, p.Name, p.Color, p.Description, p.Order,
                p.Importance.ToString(),
                p.CastIds, p.Steps.Select(s => new Novalist.Sdk.Automation.PlotlineStep(
                    s.Id, s.Text, s.SceneId, s.Resolved, s.Order)).ToArray(), p.Properties)), offset, limit), ct);

    private static Novalist.Sdk.Automation.TimelineTrack ToTrack(Novalist.Core.Models.TimelineTrack track)
        => new(track.Id, track.Name);

    private static TimelineEvent ToEvent(TimelineManualEvent e)
        => new(e.Id, e.Title, e.Date, e.EndDate, e.Description, e.CategoryId, e.LinkedChapterGuid,
            e.LinkedSceneId, e.Order, e.Characters, e.Locations, e.TimelineIds, e.DependsOnEventId,
            e.DependsOnOffsetDays, e.DependsOnFrom, e.DateLocked, e.StructureTemplateId, e.Properties);

    private Task<T> ReadPlanningAsync<T>(Func<T> read, CancellationToken ct) => RunAsync(_ =>
    {
        if (!CanReadPlanning)
            throw new AutomationException("Enable planning access in Novalist first.");
        return Task.FromResult(Snapshot(read()));
    }, ct);

    private Task<TimelineEdit<T>> EditTimelineAsync<T>(string revision, Func<TimelineRpc, T> edit,
        CancellationToken ct) => RunAsync(async token =>
    {
        if (!CanWritePlanning)
            throw new AutomationException("Enable planning edits in Novalist first.");
        if (!IsUnlinkedPath(Path.Combine(_readProjectRoot, ".novalist", "settings.json"), _readProjectRoot))
            throw new AutomationException("Timeline settings are linked or outside the open project.");
        if (!string.Equals(revision, TimelineRevision(), StringComparison.Ordinal))
            throw new AutomationException("The timeline changed. Read it again and use the new revision.");

        var settings = _workspace.Projects.ProjectSettings;
        var original = settings.Timeline;
        settings.Timeline = Snapshot(original);
        T result;
        string nextRevision;
        try
        {
            result = edit(new TimelineRpc(_workspace));
            nextRevision = TimelineRevision();
            token.ThrowIfCancellationRequested();
            if (revision != nextRevision)
                await _workspace.Projects.SaveProjectSettingsAsync();
        }
        catch (Exception ex)
        {
            settings.Timeline = original;
            if (ex is ArgumentException or MalformedLineException or JsonException)
                throw new AutomationException(ex is JsonException
                    ? "A CSV list contains invalid JSON." : ex.Message);
            throw;
        }
        if (revision != nextRevision)
            _workspace.UiBridge.TimelineChanged();
        return new TimelineEdit<T>(Snapshot(result), nextRevision);
    }, ct);

    private static T Snapshot<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    private string TimelineRevision() => ContentHasher.Hash(JsonSerializer.Serialize(new
    {
        Timeline.Timelines, Timeline.Categories, Timeline.ManualEvents, Timeline.StructureTemplateId
    }));

    private Novalist.Core.Models.TimelineTrack FindTimeline(string id) => Timeline.Timelines.FirstOrDefault(t => t.Id == id)
        ?? throw new AutomationException("Unknown timeline. Use planning_list_timelines to see timeline IDs.");

    private TimelineManualEvent FindEvent(string id) => Timeline.ManualEvents.FirstOrDefault(e => e.Id == id)
        ?? throw new AutomationException("Unknown event. Use planning_list_timeline_events to see event IDs.");

    private string ValidateTimelineName(string name, string? id = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new AutomationException("Supply a timeline name.");
        var title = name.Trim();
        if (Timeline.Timelines.Any(t => t.Id != id && string.Equals(t.Name, title, StringComparison.OrdinalIgnoreCase)))
            throw new AutomationException("A timeline already has that name.");
        return title;
    }

    private void ValidateEventDependency(string? id, string? anchorId, string? from)
    {
        if (from != null && from is not (TimelineDependencies.FromStart or TimelineDependencies.FromEnd))
            throw new AutomationException("Set dependsOnFrom to start or end.");
        var current = anchorId?.Trim();
        if (string.IsNullOrEmpty(current)) return;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (id != null) seen.Add(id);
        FindEvent(current);
        while (!string.IsNullOrEmpty(current) && Timeline.ManualEvents.FirstOrDefault(e => e.Id == current) is { } anchor)
        {
            if (!seen.Add(current))
                throw new AutomationException("The dependency would form a cycle.");
            current = anchor.DependsOnEventId;
        }
    }
}

#endif
