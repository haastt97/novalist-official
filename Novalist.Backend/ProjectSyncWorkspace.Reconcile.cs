#if NOVALIST_COLLABORATION
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Novalist.Sync.Client;
using Novalist.Sync.Client.UserSync;

namespace Novalist.Backend;

internal sealed partial class ProjectSyncWorkspace
{
    internal sealed record SceneChoice(string SceneId, string Keep);
    internal sealed record SceneChange(string SceneId, string Chapter, string Title, string Change,
        string Baseline, string Local, string Remote);
    internal sealed record SceneReview(string? Token, SceneChange[] Scenes, string? Blocked,
        string[]? MissingLocal = null, string[]? MissingRemote = null)
    {
        // A blocked scene comparison can still support a reviewed whole-copy choice.
        public string WholeCopyToken { get; init; } = string.Empty;
    }

    private string WholeCopyFingerprint(string root, Link link, string localHash,
        IReadOnlyList<UserSyncRevision> versions, IReadOnlyList<UserSyncRevision> heads)
    {
        // Heads are sorted by ID by UserSyncHistory. Bind the choice to the
        // reviewed revisions and setup even when there is no common baseline.
        var baseline = versions.SingleOrDefault(v => v.Id == link.Baseline);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            root, workspace.Projects.ActiveDraftRoot, link, localHash, baseline, heads
        })));
    }

    internal async Task<SceneReview> ReviewAsync(Guid[] expectedHeads, CancellationToken ct)
    {
        workspace.RequireNoSharedSession();
        var root = CurrentRoot();
        var link = await RequireLinkAsync(root, ct);
        var store = await GetStoreAsync(link, root, ct);
        await using var local = await CaptureAsync(root, ct);
        var plan = await CompareAsync(root, link, store, local, expectedHeads, ct);
        return plan.Review;
    }

    internal async Task<SyncResult> ReconcileAsync(Guid[] expectedHeads, string token, SceneChoice[] choices,
        CancellationToken ct)
    {
        workspace.RequireNoSharedSession();
        var root = CurrentRoot();
        var link = await RequireLinkAsync(root, ct);
        var store = await GetStoreAsync(link, root, ct);
        await using var local = await CaptureAsync(root, ct);
        var plan = await CompareAsync(root, link, store, local, expectedHeads, ct);
        if (plan.Review.Blocked != null)
            throw new InvalidOperationException("These versions cannot be combined by scene. Review the whole copies.");
        if (token != plan.Review.Token)
            throw new IOException("The project changed since the review. Sync again to review the latest edits.");

        var replacements = plan.Resolve(choices);
        await using var merged = TemporaryArchive();
        await WriteCombinedAsync(local, merged, replacements, ct);
        var revision = AttributeRevision(await UserSyncCheckpoint.DescribeAsync(merged, expectedHeads.Single(), ct), link);

        // The working copy may contain unpublished changes. Preserve it in
        // full before touching the store. Its peer's immutable revision stays
        // in the history as the parent of the combined revision.
        var recovery = Path.Combine(settings, "Recovered", Guid.NewGuid().ToString("N"));
        local.Position = 0;
        await ProjectCheckpoint.InstallAsync(local, recovery, UserSyncCheckpoint.MaxArchiveBytes, ct);
        var currentHeads = UserSyncHistory.Heads(await store.ListAsync(ct));
        await using var check = await CaptureAsync(root, ct);
        if (CurrentRoot() != root || await RequireLinkAsync(root, ct) != link ||
            currentHeads.Count != 1 || currentHeads[0].Id != revision.ParentId ||
            await UserSyncCheckpoint.GetContentHashAsync(check, ct) != plan.LocalHash)
            throw new IOException("The project changed during review. Both versions are intact. Sync again.");

        merged.Position = 0;
        await store.PublishAsync(revision, merged, ct);
        await InstallAsync(store, revision, root, link, ct, plan.LocalHash);
        var project = await workspace.OpenProjectAsync(root);
        await RememberInstalledAsync(root, link, revision.Id);
        return new(View(link, "uploaded") with { RecoveryPath = recovery }, project);
    }

    private async Task<ScenePlan> CompareAsync(string root, Link link, IUserSyncStore store,
        Stream local, Guid[] expectedHeads, CancellationToken ct)
    {
        var versions = await store.ListAsync(ct);
        var heads = UserSyncHistory.Heads(versions);
        var hash = await UserSyncCheckpoint.GetContentHashAsync(local, ct);
        if (!heads.Select(head => head.Id).ToHashSet().SetEquals(expectedHeads) ||
            Decide(versions, link, hash).Action != UserSyncAction.Conflict)
            throw new IOException("The available versions changed. Sync again to review them.");

        ScenePlan Reviewed(ScenePlan plan) => plan with
        {
            Review = plan.Review with { WholeCopyToken = WholeCopyFingerprint(root, link, hash, versions, heads) }
        };

        // Heads validates the full acyclic history, including all parents.
        // With just one head, every stored revision is its ancestor.
        if (heads.Count != 1 || expectedHeads.Length != 1 || link.Baseline == null)
            return Reviewed(ScenePlan.Blocked("history"));
        var basis = versions.Single(v => v.Id == link.Baseline);
        var remote = heads[0];
        await using var original = await OpenArchiveAsync(store, basis.Id, ct);
        await using var other = await OpenArchiveAsync(store, remote.Id, ct);
        await UserSyncCheckpoint.VerifyAsync(basis, original, ct);
        await UserSyncCheckpoint.VerifyAsync(remote, other, ct);
        await VerifyProjectIdentityAsync(original, root, ct);
        await VerifyProjectIdentityAsync(other, root, ct);
        var token = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{link.Id}/{basis.Id}/{basis.ArchiveHash}/{remote.Id}/{remote.ArchiveHash}/{hash}/{workspace.Projects.ActiveDraftRoot}")));
        return Reviewed(await CompareFilesAsync(root, original, local, other, hash, token, ct));
    }

    // Stream unchanged assets directly from the fresh local capture. The
    // only bytes added to this archive were chosen from verified scene files.
    private static async Task WriteCombinedAsync(Stream local, Stream destination,
        Dictionary<string, byte[]> replacements, CancellationToken ct)
    {
        local.Position = 0;
        using var input = new ZipArchive(local, ZipArchiveMode.Read, leaveOpen: true);
        var manifest = await ProjectCheckpoint.ReadManifestAsync(input, UserSyncCheckpoint.MaxArchiveBytes, ct);
        using var output = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        var files = new List<CheckpointFile>();
        foreach (var file in manifest.Files)
        {
            var name = "files/" + file.Path;
            await using var dest = output.CreateEntry(name, CompressionLevel.Fastest).Open();
            if (replacements.TryGetValue(file.Path, out var bytes))
            {
                await dest.WriteAsync(bytes, ct);
                files.Add(new(file.Path, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))));
            }
            else
            {
                await using var source = input.GetEntry(name)!.Open();
                await source.CopyToAsync(dest, ct);
                files.Add(file);
            }
        }
        await using var entry = output.CreateEntry("manifest.json", CompressionLevel.Fastest).Open();
        await JsonSerializer.SerializeAsync(entry, manifest with { Files = files }, cancellationToken: ct);
    }
}
#endif
