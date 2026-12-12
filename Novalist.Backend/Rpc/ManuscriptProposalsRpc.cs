#if NOVALIST_IMPORT_API
using Novalist.Backend.Extensions;
using Novalist.Sdk.Automation;
using StreamJsonRpc;

namespace Novalist.Backend.Rpc;

internal sealed record PendingProposal(string Id, string BatchId, string ChapterTitle, string SceneTitle, SceneEditProposal Edit);

/// <summary>
/// In-memory, scoped to the current open draft. A disconnected client cannot
/// withdraw a writer's review. Draft switches and project closes discard it.
/// Both delivery and review run under the same workspace gate.
/// </summary>
internal sealed class ManuscriptProposalsRpc(Workspace workspace, SemaphoreSlim gate)
{
    private readonly List<PendingProposal> _pending = [];
    private AutomationSession? _scope;

    internal void DiscardIfScopeChanged()
    {
        if (_scope is { Matches: false }) Clear();
    }

    internal void Clear()
    {
        _pending.Clear();
        _scope?.Dispose();
        _scope = null;
    }

    internal void Add(List<PendingProposal> batch)
    {
        DiscardIfScopeChanged();
        if (_pending.Count + batch.Count > 100)
            throw new AutomationException("The Inbox can hold 100 pending proposals. Review existing proposals first.");
        if (batch.Any(item => _pending.Any(row => row.Edit == item.Edit)))
            throw new AutomationException("An identical proposal is already pending.");
        _scope ??= new AutomationSession(workspace, gate);
        _pending.AddRange(batch);
        workspace.UiBridge.ProposalsChanged();
    }

    [JsonRpcMethod("proposals/inbox")]
    public PendingProposal[] Inbox()
    {
        DiscardIfScopeChanged();
        return [.. _pending];
    }

    [JsonRpcMethod("proposals/decide")]
    public async Task<string> DecideAsync(string id, string action, string? replacement, CancellationToken ct)
    {
        DiscardIfScopeChanged();
        var item = _pending.FirstOrDefault(row => row.Id == id);
        if (_scope == null || item == null) return "missing";
        if (action == "accept")
        {
            var edit = item.Edit;
            if (workspace.Editing.IsBusy(edit.ChapterId, edit.SceneId)) return "unsaved";
            replacement ??= edit.ReplacementText;
            if (replacement.Length > 4000 || replacement == edit.OriginalText || replacement.Contains('\n') || replacement.Contains('\r'))
                return "invalid";
            SceneEditResult? result;
            try { result = await _scope.AcceptProposalAsync(edit, replacement, ct); }
            catch (AutomationException) { return "unavailable"; }
            if (result == null) return "stale";

            // Only non-overlapping siblings submitted against this exact same
            // snapshot may follow our own edit. Each still needs a unique match
            // on acceptance. Other batches retain their original revision.
            for (var i = 0; i < _pending.Count; i++)
            {
                var row = _pending[i];
                if (row.BatchId == item.BatchId && row.Edit.SceneId == edit.SceneId
                    && row.Edit.ChapterId == edit.ChapterId && row.Edit.SceneRevision == edit.SceneRevision)
                    _pending[i] = row with { Edit = row.Edit with { SceneRevision = result.SceneRevision } };
            }
        }
        else if (action != "reject") return "invalid";

        _pending.RemoveAll(row => row.Id == id);
        if (_pending.Count == 0) Clear();
        workspace.UiBridge.ProposalsChanged();
        return "ok";
    }
}
#endif
