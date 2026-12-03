#if NOVALIST_COLLABORATION
using Novalist.Sync.Client;

namespace Novalist.Backend;

public sealed partial class Workspace
{
    private SharedProjectFiles? sharedProjectFiles;
    private Dictionary<string, byte[]> sharedDiskFiles = new(StringComparer.Ordinal);
    private bool projectingSharedFiles;
    private long projectingSharedSequence;

    /// <param name="joining">The project was just installed from <paramref name="archive"/> and opened.
    /// The checkpoint was verified on install, so bound files are not checked against its hashes again;
    /// anything opening the project rewrote is instead tracked as a local edit and published on the next flush.</param>
    internal async Task AttachSharedProjectAsync(Guid sessionId, CollaborationSession session,
        SharedProjectState state, Stream archive, CancellationToken ct, bool joining = false)
    {
        archive.Position = 0;
        var baseline = await ProjectCheckpoint.ReadFilesAsync(archive, long.MaxValue, ct);
        (state, baseline) = await ReconcileSharedSourceFormattingAsync(state, baseline, ct);
        var opened = joining ? await ChangedSinceCheckpointAsync(baseline, ct) : [];
        await AttachSharedProjectAsync(sessionId, session, state, ct, verifySource: !joining);
        var files = new SharedProjectFiles(session, ApplySharedProjectFilesAsync);
        if (DispatchSharedUpdate is { } dispatch) files.DispatchRemote = dispatch;
        try
        {
            sharedProjectFiles = files;
            sharedDiskFiles = await ReadSharedFilesAsync(sharedRoot ?? throw new InvalidOperationException("The shared project is closed."), ct);
            await files.StartAsync(baseline, state, ct);
            sharedDiskFiles = await ReadSharedFilesAsync(sharedRoot ?? throw new InvalidOperationException("The shared project is closed."), ct);
            if (opened.Count > 0) TrackOpenedChanges(await files.SnapshotAsync(ct), opened);
        }
        catch
        {
            sharedProjectFiles = null;
            await files.DisposeAsync();
            await DetachSharedScenesAsync();
            throw;
        }
    }

    /// <summary>Shared files that differ from the checkpoint they were installed from, because
    /// opening the project wrote to them (an extension registering its entity type, a migration).</summary>
    private async Task<IReadOnlyList<string>> ChangedSinceCheckpointAsync(IReadOnlyDictionary<string, byte[]> checkpoint, CancellationToken ct)
    {
        var current = await ReadSharedFilesAsync(Projects.ProjectRoot ?? throw new InvalidOperationException("Open a project first."), ct);
        var changed = new List<string>();
        foreach (var path in checkpoint.Keys.Concat(current.Keys).Distinct(StringComparer.Ordinal))
        {
            var installed = checkpoint.TryGetValue(path, out var content) ? await SharedProjectFiles.FilterContentAsync(path, content, ct) : null;
            if (!SameSharedFileContent(path, installed, current.GetValueOrDefault(path))) changed.Add(path);
        }
        return changed;
    }

    /// <summary>Records each opened change as an unflushed local write against the current
    /// canonical shared files, so the next flush publishes it like any other edit instead of
    /// keeping it on this machine only.</summary>
    private void TrackOpenedChanges(IReadOnlyDictionary<string, byte[]> canonical, IReadOnlyList<string> opened)
    {
        foreach (var path in opened)
        {
            var baseline = canonical.GetValueOrDefault(path);
            var current = sharedDiskFiles.GetValueOrDefault(path);
            if (SameSharedFileContent(path, baseline, current)) continue;
            sharedPendingWrites[path] = current;
            if (baseline is not null) sharedDiskFiles[path] = baseline;
            else sharedDiskFiles.Remove(path);
        }
    }

    internal async Task FlushSharedProjectFilesAsync(bool pendingOnly = false)
    {
        if (projectingSharedFiles || sharedProjectFiles is not { } files || sharedRoot is not { } root) return;
        if (pendingOnly && sharedPendingWrites.Count == 0 && !sharedWriteRejected) return;
        var ct = CancellationToken.None;
        var canonical = await files.SnapshotAsync(ct);
        var current = await ReadSharedFilesAsync(root, ct);
        var previous = new Dictionary<string, byte[]>(sharedDiskFiles, StringComparer.Ordinal);
        await ValidatePendingSharedFilesAsync(root, previous, current, ct);
        var changes = new List<SharedFileChange>();
        foreach (var path in previous.Keys.Concat(current.Keys).Distinct(StringComparer.Ordinal))
        {
            var before = previous.GetValueOrDefault(path);
            var after = current.GetValueOrDefault(path);
            if (SameSharedFileContent(path, before, after)) continue;
            var reference = canonical.GetValueOrDefault(path);
            if (before is not null) before = MaskSeparatelySharedContent(path, before, reference);
            if (after is not null) after = MaskSeparatelySharedContent(path, after, reference);
            if (!SameSharedFileContent(path, before, after)) changes.Add(new(path, before, after));
        }
        if (changes.Count > 0)
        {
            try
            {
                var bindings = await CaptureAddedBindingsAsync(changes, ct);
                await files.CommitAsync(changes, bindings, ct);
            }
            catch
            {
                sharedWriteRejected = true;
                await ValidatePendingSharedFilesAsync(root, new(sharedDiskFiles, StringComparer.Ordinal), await ReadSharedFilesAsync(root, ct), ct);
                throw;
            }
        }
        sharedDiskFiles = changes.Count == 0 ? current : await ReadSharedFilesAsync(root, ct);
        sharedPendingWrites.Clear();
    }

    private async Task ApplySharedProjectFilesAsync(SharedProjectProjection projection, CancellationToken ct)
    {
        using var projectionScope = BeginSharedProjection();
        var root = sharedRoot ?? throw new InvalidOperationException("The shared project is closed.");
        projectingSharedFiles = true;
        projectingSharedSequence = projection.Sequence;
        try
        {
            if (projection.DocumentUpdates.Count > 0) await RequireSharedScenes(sharedSession).ValidateStructureAsync(projection.DocumentUpdates, ct);
            if (projection.MetadataUpdates.Count > 0)
                await (sharedFields ?? throw new InvalidOperationException("The shared fields are closed.")).ValidateStructureAsync(projection.MetadataUpdates, ct);
            foreach (var recovery in projection.Recoveries)
                await WriteSharedFileRecoveryAsync(root, recovery.Id, recovery.Path, recovery.Content);
            foreach (var change in projection.Changes.OrderBy(change => change.Path == ".novalist/project.json"))
            {
                await PrepareSharedProjectionPathAsync(change.Path);
                var path = SharedProjectPath.Resolve(root, change.Path);
                var current = await FileService.ExistsAsync(path) ? await FileService.ReadBytesAsync(path) : null;
                var structural = current is null ? null : MaskSeparatelySharedContent(change.Path, current, change.Before);
                var merged = SharedFileMerge.Apply(change, structural);
                if (merged.Conflict && current is not null)
                    await WriteSharedFileRecoveryAsync(root, projection.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture), change.Path, current);
                if (merged.Content is { } content)
                    await FileService.WriteBytesAsync(path, current is null ? content : MaskSeparatelySharedContent(change.Path, content, current));
                else await FileService.DeleteFileAsync(path);
            }
            await AddSharedProjectBindingsAsync(projection.AddedState, ct);
            if (projection.MetadataUpdates.Count > 0)
                await (sharedFields ?? throw new InvalidOperationException("The shared fields are closed.")).ApplyStructureAsync(projection.MetadataUpdates, projection.Sequence, ct);
            if (projection.DocumentUpdates.Count > 0) await RequireSharedScenes(sharedSession).ApplyStructureAsync(projection.DocumentUpdates, ct);
            foreach (var change in projection.Changes)
            {
                var path = SharedProjectPath.Resolve(root, change.Path);
                if (await FileService.ExistsAsync(path)) sharedDiskFiles[change.Path] = await SharedProjectFiles.FilterContentAsync(
                    change.Path, await FileService.ReadBytesAsync(path), ct);
                else sharedDiskFiles.Remove(change.Path);
            }
            await ReloadSharedWorkspaceAsync();
            if (Coordinator?.Notify is { } notify)
                await notify("collaboration/projectUpdated", new { sessionId = sharedSession, state = BuildState() });
        }
        finally { projectingSharedFiles = false; }
    }

    private async Task WriteSharedFileRecoveryAsync(string root, string id, string source, byte[] content)
    {
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
        var path = SharedProjectPath.Resolve(root, $"Recovered edits/{sharedSession:N}/{id}/{hash}/{Path.GetFileName(source)}");
        await FileService.WriteBytesAsync(path, content);
    }

    private async Task DetachSharedProjectFilesAsync(bool flush = true)
    {
        if (sharedProjectFiles is { } files)
        {
            if (flush) await FlushSharedProjectFilesAsync();
            await files.DisposeAsync();
        }
        sharedProjectFiles = null;
        sharedDiskFiles.Clear();
        sharedPendingWrites.Clear();
        sharedWriteRejected = false;
    }

    private static bool SameFileBytes(byte[]? left, byte[]? right) =>
        left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);
}
#endif
