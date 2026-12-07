using System.ComponentModel;
using ModelContextProtocol.Server;
using Novalist.Sdk.Automation;
using static Novalist.Extensions.Mcp.AutomationToolErrors;

namespace Novalist.Extensions.Mcp;

internal sealed class PlanningMcpTools(IAutomationSession scope)
{
    internal const string ToolPrefix = "planning_";
    private const string Revision = "Current revision from planning_list_timelines or the last successful timeline change.";

    [McpServerTool(Name = ToolPrefix + "list_timelines", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("List project timelines and event categories, with the revision needed for timeline edits.")]
    public Task<TimelineCatalog> ListTimelines(CancellationToken ct) => TranslateAsync(() => scope.ListTimelinesAsync(ct));

    [McpServerTool(Name = ToolPrefix + "list_timeline_events", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("List saved manual events and their editable fields. Omit timelineId for all timelines, or pass an ID from planning_list_timelines.")]
    public Task<TimelineEventPage> ListEvents(CancellationToken ct, string? timelineId = null, int offset = 0,
        int limit = 50) => TranslateAsync(() => scope.ListTimelineEventsAsync(timelineId, offset, limit, ct));

    [McpServerTool(Name = ToolPrefix + "create_timeline", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Create an empty timeline with a unique name.")]
    public Task<TimelineEdit<TimelineTrack>> CreateTimeline(string name, [Description(Revision)] string revision,
        CancellationToken ct) => TranslateAsync(() => scope.CreateTimelineAsync(name, revision, ct));

    [McpServerTool(Name = ToolPrefix + "rename_timeline", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Rename an existing timeline by ID.")]
    public Task<TimelineEdit<TimelineTrack>> RenameTimeline(string timelineId, string name,
        [Description(Revision)] string revision, CancellationToken ct)
        => TranslateAsync(() => scope.RenameTimelineAsync(timelineId, name, revision, ct));

    [McpServerTool(Name = ToolPrefix + "remove_timeline", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Remove a timeline. Choose move with targetTimelineId, orphan to keep events in a new timeline, or delete to delete the events from every timeline.")]
    public Task<TimelineEdit<string>> RemoveTimeline(string timelineId, string disposition,
        [Description(Revision)] string revision, CancellationToken ct, string? targetTimelineId = null)
        => TranslateAsync(() => scope.RemoveTimelineAsync(timelineId, disposition, targetTimelineId, revision, ct));

    [McpServerTool(Name = ToolPrefix + "save_timeline_event", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Create a manual event or edit one by eventId. Omitted fields retain existing values. Use empty strings to clear text or links and an empty timelineIds array to use the first timeline. Date edits can move dependent events.")]
    public Task<TimelineEdit<TimelineEvent>> SaveEvent(TimelineEventPatch fields,
        [Description(Revision)] string revision, CancellationToken ct, string? eventId = null)
        => TranslateAsync(() => scope.SaveTimelineEventAsync(eventId, fields, revision, ct));

    [McpServerTool(Name = ToolPrefix + "delete_timeline_event", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Delete a manual event from all its timelines. Dependent events keep their dates and lose the link to this event.")]
    public Task<TimelineEdit<string>> DeleteEvent(string eventId, [Description(Revision)] string revision,
        CancellationToken ct) => TranslateAsync(() => scope.DeleteTimelineEventAsync(eventId, revision, ct));

    [McpServerTool(Name = ToolPrefix + "list_timeline_templates", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("List timeline structure templates available to the open project.")]
    public Task<ItemPage<TimelineTemplate>> ListTemplates(CancellationToken ct, int offset = 0, int limit = 50)
        => TranslateAsync(() => scope.ListTimelineTemplatesAsync(offset, limit, ct));

    [McpServerTool(Name = ToolPrefix + "apply_timeline_template", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Apply a timeline structure template. Replaces unused beats from the previous template and keeps authored events.")]
    public Task<TimelineEdit<string>> ApplyTemplate(string templateId, [Description(Revision)] string revision,
        CancellationToken ct) => TranslateAsync(() => scope.ApplyTimelineTemplateAsync(templateId, revision, ct));

    [McpServerTool(Name = ToolPrefix + "import_timeline_outline", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Append manual events from Novalist Outline CSV content. Supply CSV text, including the header. Unknown timeline and category names are created. A successful import changes the revision.")]
    public Task<TimelineEdit<int>> ImportOutline(string csv, [Description(Revision)] string revision,
        CancellationToken ct) => TranslateAsync(() => scope.ImportTimelineOutlineAsync(csv, revision, ct));

    [McpServerTool(Name = ToolPrefix + "export_timeline_outline", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read the project’s manual timeline outline as CSV text. Continue with nextOffset and restart if contentHash changes.")]
    public Task<TextPage> ExportOutline(CancellationToken ct, int offset = 0, int limit = 4000)
        => TranslateAsync(() => scope.ExportTimelineOutlineAsync(offset, limit, ct));

    [McpServerTool(Name = ToolPrefix + "get_book_premise", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read the open book’s premise, act summaries, pitch and narrative voice.")]
    public Task<BookPremise> GetPremise(CancellationToken ct) => TranslateAsync(() => scope.GetPremiseAsync(ct));

    [McpServerTool(Name = ToolPrefix + "list_plotlines", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("List the open book’s plotlines, including descriptions, cast IDs and story steps.")]
    public Task<ItemPage<Plotline>> ListPlotlines(CancellationToken ct, int offset = 0, int limit = 50)
        => TranslateAsync(() => scope.ListPlotlinesAsync(offset, limit, ct));
}
