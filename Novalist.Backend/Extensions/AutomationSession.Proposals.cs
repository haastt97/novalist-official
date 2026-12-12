#if NOVALIST_IMPORT_API
using Novalist.Sdk.Automation;
using Novalist.Backend.Rpc;

namespace Novalist.Backend.Extensions;

internal sealed partial class AutomationSession
{
    public Task<ProposalReceipt> ProposeSceneEditsAsync(SceneEditProposal[] edits, CancellationToken ct)
        => RunAsync(async token =>
        {
            if (!ProposalsEnabled || _proposals == null)
                throw new AutomationException("Enable Propose only in Novalist before submitting edits.");
            if (edits is not { Length: >= 1 and <= 20 })
                throw new AutomationException("Submit between 1 and 20 proposals at a time.");
            if (edits.Any(edit => edit == null || string.IsNullOrWhiteSpace(edit.ChapterId)
                || string.IsNullOrWhiteSpace(edit.SceneId) || string.IsNullOrWhiteSpace(edit.SceneRevision)
                || string.IsNullOrWhiteSpace(edit.Reason) || edit.Reason.Length > 500
                || edit.OriginalText is not { Length: <= 4000 } || edit.ReplacementText is not { Length: <= 4000 }))
                throw new AutomationException("Supply scene IDs, revision, passages up to 4000 characters and a reason up to 500 characters.");

            var batch = Guid.NewGuid().ToString("N");
            var pending = new List<PendingProposal>();
            foreach (var group in edits.GroupBy(edit => (edit.ChapterId, edit.SceneId)))
            {
                var (chapter, scene) = group.Key;
                if (_workspace.Editing.IsBusy(chapter, scene))
                    throw new AutomationException("Save pending changes in Novalist and read the scene again.");
                var (document, snapshot) = await ReadSceneDocumentAsync(chapter, scene, token);
                EnsureWritable(document);
                var prose = SceneSearchText(snapshot.Html);
                var spans = new List<(int Start, int End)>();
                foreach (var edit in group)
                {
                    if (edit.SceneRevision != snapshot.Hash)
                        throw new AutomationException("The scene changed. Read it again and use its new sceneRevision.");
                    var start = FindPassage(snapshot.Html, prose, edit.OriginalText, edit.ReplacementText);
                    var end = start + edit.OriginalText.Length;
                    if (spans.Any(span => span.Start == start || start < span.End && end > span.Start))
                        throw new AutomationException("Proposed passages in a scene must not overlap.");
                    spans.Add((start, end));
                    pending.Add(new(Guid.NewGuid().ToString("N"), batch, document.Chapter.Title, document.Scene.Title, edit));
                }
            }

            token.ThrowIfCancellationRequested();
            if (!Matches || !ProposalsEnabled) throw new AutomationException("Proposal access changed.");
            // Publish the entire batch only after all scenes have passed validation.
            _proposals.Add(pending);
            return new ProposalReceipt(batch, pending.Count);
        }, ct);

    // Only the desktop Inbox calls this, under its RPC workspace lease. No SDK
    // or MCP method can make an author decision or acquire direct write access.
    internal async Task<SceneEditResult?> AcceptProposalAsync(SceneEditProposal edit, string replacement, CancellationToken ct)
    {
        var (document, snapshot) = await ReadSceneDocumentAsync(edit.ChapterId, edit.SceneId, ct);
        if (edit.SceneRevision != snapshot.Hash) return null;
        EnsureWritable(document);
        return await CommitEditAsync(document, snapshot, edit.OriginalText, replacement, ct);
    }
}
#endif
