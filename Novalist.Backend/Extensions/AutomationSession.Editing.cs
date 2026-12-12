#if NOVALIST_IMPORT_API
using System.Net;
using System.Text.RegularExpressions;
using Novalist.Sdk.Automation;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Utilities;

namespace Novalist.Backend.Extensions;

internal sealed partial class AutomationSession
{
    private static readonly char[] LineBreaks = ['\r', '\n'];

    public Task<SceneEditResult> ReplaceSceneTextAsync(
        string chapterId, string sceneId, string sceneRevision, string original, string replacement, CancellationToken ct)
        => RunAsync(async token =>
        {
            if (!WriteEnabled)
                throw new AutomationException("Enable manuscript MCP write access in Novalist before editing.");
            if (_workspace.Editing.IsBusy(chapterId, sceneId))
                throw new AutomationException("This scene has unsaved changes. Save it in Novalist and read it again before editing.");

            var (document, snapshot) = await ReadSceneDocumentAsync(chapterId, sceneId, token);
            if (!string.Equals(sceneRevision, snapshot.Hash, StringComparison.Ordinal))
                throw new AutomationException("The scene changed. Read it again and use its new sceneRevision.");
            EnsureWritable(document);
            return await CommitEditAsync(document, snapshot, original, replacement, token);
        }, ct);

    private async Task<SceneEditResult> CommitEditAsync(ResolvedWritingScene document, WritingSceneSnapshot snapshot,
        string original, string replacement, CancellationToken token)
    {
        var edited = EditProse(snapshot.Html, original, replacement);
        var change = new Novalist.Core.Models.SceneChange(snapshot.Ref, snapshot.Revision, snapshot.Html, edited, snapshot.Hash);
        var snapshots = new SnapshotService(_workspace.Projects, _workspace.FileService);
        var request = new WritingCommitRequest(Guid.NewGuid().ToString("N"), _workspace.Coordinator?.Epoch ?? 0, [change], []);
        var result = await new WritingMutationCoordinator(_workspace).CommitWithSnapshotAsync(request,
            () => snapshots.TakeWritingContentAsync(document, "Before MCP edit", snapshot.Html), token);
        if (result.Status != "committed")
            throw new AutomationException("The scene could not be saved. Read it again before retrying or check it in Novalist.");
        var revision = result.Hashes!.Single().Hash;
        var (_, saved) = _workspace.ResolveScene(document.Chapter.Guid, document.Scene.Id);
        _workspace.UiBridge.WritingContentChanged(_projectRoot, request.ExpectedEpoch, snapshot.Ref, revision, saved.WordCount);
        return new SceneEditResult(revision);
    }

    private void EnsureWritable(ResolvedWritingScene document)
    {
#if NOVALIST_COLLABORATION
        try { _workspace.RequireUnsharedWritingPath(document.Path); }
        catch (InvalidOperationException) { throw new AutomationException("Edit this collaborative scene in Novalist."); }
#endif
        // Use Novalist's journal and snapshot writers only when the storage paths
        // stay in the draft. Refuse linked files even if they resolve within it.
        var scene = Path.Combine(_readDraftRoot, Path.GetRelativePath(_draftRoot, document.Path));
        var manifest = Path.Combine(_readDraftRoot, "scenes.json");
        var snapshotDirectory = Path.Combine(_readDraftRoot, document.Book.SnapshotFolder, document.Scene.Id);
        if (!IsUnlinkedPath(scene, _readDraftRoot) || !IsUnlinkedPath(manifest, _readDraftRoot)
            || !IsUnlinkedPath(snapshotDirectory, _readDraftRoot))
            throw new AutomationException("The scene or its draft storage is linked or outside the shared draft.");

        var history = Path.Combine(_readProjectRoot, Path.GetRelativePath(_projectRoot, _workspace.WordHistory.HistoryFilePath!));
        if (!IsUnlinkedPath(WritingOperationJournal.StorageDirectory(_readProjectRoot), _readProjectRoot)
            || !IsUnlinkedPath(history, _readProjectRoot))
            throw new AutomationException("The project's writing journal or word history is linked or outside the project.");
    }

    private static HtmlSearchText SceneSearchText(string html)
        => new(html, extendedBlockBoundaries: true, protectFootnotes: true);

    private static int FindPassage(string html, HtmlSearchText prose, string original, string replacement)
    {
        if (original is null || replacement is null || original == replacement
            || original.IndexOfAny(LineBreaks) >= 0 || replacement.IndexOfAny(LineBreaks) >= 0)
            throw new AutomationException("Supply different single-line strings for originalText and replacementText.");
        if (TrackedChanges.HasChanges(html))
            throw new AutomationException("Review the scene's pending suggestions in Novalist before editing through MCP.");

        if (original.Length == 0 && string.IsNullOrWhiteSpace(prose.Text)) return 0;
        var first = prose.Text.IndexOf(original, StringComparison.Ordinal);
        if (original.Length == 0 || first < 0 || first != prose.Text.LastIndexOf(original, StringComparison.Ordinal))
            throw new AutomationException("Choose a passage that appears exactly once in the saved scene.");
        if (prose.OverlapsEntityMention(first, original.Length))
            throw new AutomationException("Choose a passage outside linked Codex names. Edit those names in Novalist.");
        return first;
    }

    private static string EditProse(string html, string original, string replacement)
    {
        var prose = SceneSearchText(html);
        FindPassage(html, prose, original, replacement);
        if (original.Length == 0)
            return $"{html}<p>{WebUtility.HtmlEncode(replacement)}</p>";

        var pattern = new Regex(Regex.Escape(original), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        return prose.Replace(pattern, replacement).Html;
    }
}

#endif
