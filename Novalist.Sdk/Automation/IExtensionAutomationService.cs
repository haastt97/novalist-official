using System.Text.Json.Serialization;

namespace Novalist.Sdk.Automation;

/// <summary>Project-scoped automation for integrations enabled by the writer.</summary>
public interface IExtensionAutomationService
{
    bool CanOpenSession { get; }
    event Action? AvailabilityChanged;
    IAutomationSession OpenSession();
}

/// <summary>A lease on the currently open project, book and draft. Disposing it revokes access.</summary>
public interface IAutomationSession : IDisposable
{
    CancellationToken Stopped { get; }
    bool Matches { get; }
    string BookName { get; }
    string DraftName { get; }
    bool WriteEnabled { get; set; }
    bool ProposalsEnabled { get; set; }
    string PlanningAccess { get; set; }
    bool CanReadPlanning { get; }
    bool CanWritePlanning { get; }
    void Stop();

    Task<BookInfo> GetBookAsync(CancellationToken ct);
    Task<ItemPage<ChapterInfo>> ListChaptersAsync(int offset, int limit, CancellationToken ct);
    Task<ItemPage<SceneInfo>> ListScenesAsync(string chapterId, int offset, int limit, CancellationToken ct);
    Task<TextPage> ReadSceneAsync(string chapterId, string sceneId, int offset, int limit, CancellationToken ct);
    Task<TextPage> ReadCodexAsync(string chapterId, string sceneId, int offset, int limit, CancellationToken ct);
    Task<ProposalReceipt> ProposeSceneEditsAsync(SceneEditProposal[] edits, CancellationToken ct);
    Task<SceneEditResult> ReplaceSceneTextAsync(string chapterId, string sceneId, string sceneRevision,
        string original, string replacement, CancellationToken ct);

    Task<TimelineCatalog> ListTimelinesAsync(CancellationToken ct);
    Task<TimelineEventPage> ListTimelineEventsAsync(string? timelineId, int offset, int limit, CancellationToken ct);
    Task<TimelineEdit<TimelineTrack>> CreateTimelineAsync(string title, string revision, CancellationToken ct);
    Task<TimelineEdit<TimelineTrack>> RenameTimelineAsync(string id, string title, string revision, CancellationToken ct);
    Task<TimelineEdit<string>> RemoveTimelineAsync(string id, string disposition, string? targetId,
        string revision, CancellationToken ct);
    Task<TimelineEdit<TimelineEvent>> SaveTimelineEventAsync(string? id, TimelineEventPatch patch, string revision,
        CancellationToken ct);
    Task<TimelineEdit<string>> DeleteTimelineEventAsync(string id, string revision, CancellationToken ct);
    Task<ItemPage<TimelineTemplate>> ListTimelineTemplatesAsync(int offset, int limit, CancellationToken ct);
    Task<TimelineEdit<string>> ApplyTimelineTemplateAsync(string id, string revision, CancellationToken ct);
    Task<TimelineEdit<int>> ImportTimelineOutlineAsync(string csv, string revision, CancellationToken ct);
    Task<TextPage> ExportTimelineOutlineAsync(int offset, int limit, CancellationToken ct);
    Task<BookPremise> GetPremiseAsync(CancellationToken ct);
    Task<ItemPage<Plotline>> ListPlotlinesAsync(int offset, int limit, CancellationToken ct);
}

/// <summary>An automation error whose message can be shown to the integration client.</summary>
public sealed class AutomationException : InvalidOperationException
{
    public AutomationException(string message) : base(message) { }
}

public sealed record BookInfo(string BookId, string Book, string DraftId, string Draft);
public sealed record ChapterInfo(string Id, string Title);
public sealed record SceneInfo(string Id, string Title);
public sealed record ItemPage<T>(IReadOnlyList<T> Items, int? NextOffset);
public sealed record TextPage(string Text, int? NextOffset, string ContentHash)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SceneRevision { get; init; }
}
public sealed record SceneEditResult(string SceneRevision);
public sealed record SceneEditProposal(string ChapterId, string SceneId, string SceneRevision,
    string OriginalText, string ReplacementText, string Reason);
public sealed record ProposalReceipt(string BatchId, int Pending);

public sealed record TimelineCatalog(IReadOnlyList<TimelineTrack> Timelines,
    IReadOnlyList<TimelineCategory> Categories, string StructureTemplateId, string Revision);
public sealed record TimelineTrack(string Id, string Name);
public sealed record TimelineCategory(string Id, string Name, string Color);
public sealed record TimelineEventPage(IReadOnlyList<TimelineEvent> Items, int? NextOffset, string Revision);
public sealed record TimelineEdit<T>(T Result, string Revision);
public sealed record TimelineEvent(string Id, string Title, string Date, string EndDate, string Description,
    string CategoryId, string LinkedChapterGuid, string LinkedSceneId, int Order,
    IReadOnlyList<string> Characters, IReadOnlyList<string> Locations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? TimelineIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DependsOnEventId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int DependsOnOffsetDays,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DependsOnFrom,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DateLocked,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StructureTemplateId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? Properties);
public sealed record TimelineEventPatch(
    string? Title = null, string? Date = null, string? EndDate = null, string? Description = null,
    string? CategoryId = null, string? LinkedChapterId = null, string[]? TimelineIds = null,
    string[]? Characters = null, string[]? Locations = null, string? DependsOnEventId = null,
    int? DependsOnOffsetDays = null, string? DependsOnFrom = null, bool? DateLocked = null);
public sealed record TimelineTemplate(string Id, string DisplayName, string Description);

public sealed record BookPremise(string Logline, string Paragraph, IReadOnlyList<PremiseAct> Acts,
    PremisePitch Pitch, NarrativeVoice Voice);
public sealed record PremiseAct(string Act, string? Summary);
public sealed record PremisePitch(string Genre, string Audience, string Comparables, string Setting, string Blurb,
    string Synopsis);
public sealed record NarrativeVoice(string NarrativePerson, string Tense);
public sealed record Plotline(string Id, string Name, string Color, string Description, int Order, string Importance,
    IReadOnlyList<string> CastIds, IReadOnlyList<PlotlineStep> Steps,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? Properties);
public sealed record PlotlineStep(string Id, string Text, string SceneId, bool Resolved, int Order);
