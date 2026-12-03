#if NOVALIST_COLLABORATION
using StreamJsonRpc;
using Novalist.Sync.Client;

namespace Novalist.Backend.Rpc;

public sealed partial class CollaborationRpc
{
    private readonly Workspace workspace;
    private readonly ISteamFriendsClient steamFriends;

    public CollaborationRpc(Workspace workspace, ISteamFriendsClient? steamFriends = null)
    {
        this.workspace = workspace;
        this.steamFriends = steamFriends ?? SteamFriendsClient.Create();
    }

    [JsonRpcMethod("collaboration/cancel")]
    public void Cancel() { workspace.PeerProjects?.Cancel(); workspace.HostedProjects?.Cancel(); }

    [JsonRpcMethod("collaboration/end")]
    public Task EndAsync() => workspace.DetachSharedScenesAsync();

    [JsonRpcMethod("collaboration/status")]
    public HostedSessionDto? Status() => workspace.HostedProjects?.Status ?? workspace.PeerProjects?.Status;

    [JsonRpcMethod("collaboration/saved")]
    public async Task<SavedHostedProjectDto?> SavedAsync()
    {
        var hosted = workspace.HostedProjects is { } persistent ? await persistent.SavedAsync() : null;
        var relay = workspace.PeerProjects is { } peers ? await peers.SavedAsync() : null;
        return relay is not null && (hosted is null || relay.LastUsed > hosted.LastUsed) ? relay : hosted;
    }

    [JsonRpcMethod("collaboration/resume")]
    public Task<HostedSessionDto> ResumeAsync(string? name = null, CancellationToken cancellationToken = default) => Peers().ResumeAsync(cancellationToken, name);

    [JsonRpcMethod("collaboration/create")]
    public Task<HostedSessionDto> CreateAsync(Uri server, string? name = null, CancellationToken cancellationToken = default) =>
        Peers().CreateAsync(server, cancellationToken, name);

    [JsonRpcMethod("collaboration/join")]
    public Task<HostedSessionDto> JoinAsync(Uri server, string link, string destination, string? name = null, CancellationToken cancellationToken = default) =>
        Peers().JoinAsync(server, link, destination, cancellationToken, name);

    [JsonRpcMethod("collaboration/invite")]
    public Task<string> InviteAsync(DateTimeOffset expiresAt, CancellationToken cancellationToken = default) =>
        workspace.HostedProjects?.IsActive == true ? Hosted().InviteAsync(expiresAt, cancellationToken) : Task.FromResult(Peers().Invite(expiresAt));

    [JsonRpcMethod("collaboration/persistent/create")]
    public Task<HostedSessionDto> CreatePersistentAsync(Uri server, CancellationToken cancellationToken = default) => Hosted().CreateAsync(server, cancellationToken);

    [JsonRpcMethod("collaboration/persistent/join")]
    public Task<HostedSessionDto> JoinPersistentAsync(Uri server, string link, string destination, CancellationToken cancellationToken = default) =>
        Hosted().JoinAsync(server, link, destination, cancellationToken);

    [JsonRpcMethod("collaboration/persistent/resume")]
    public Task<HostedSessionDto> ResumePersistentAsync(CancellationToken cancellationToken = default) => Hosted().ResumeAsync(cancellationToken);

    [JsonRpcMethod("collaboration/persistent/conflicts")]
    public IReadOnlyList<SharedMergeConflictDto> PersistentConflicts() => Hosted().Conflicts;

    [JsonRpcMethod("collaboration/persistent/resolveConflicts")]
    public Task<HostedSessionDto> ResolvePersistentConflictsAsync(IReadOnlyList<SharedMergeChoiceDto> choices, CancellationToken cancellationToken = default) =>
        Hosted().ResolveConflictsAsync(choices, cancellationToken);

    private HostedProjectWorkspace Hosted() => workspace.HostedProjects ?? throw new InvalidOperationException("Desktop collaboration is unavailable.");

    [JsonRpcMethod("collaboration/peer/host")]
    public Task<HostedSessionDto> HostPeerAsync(string address, int port, string name, CancellationToken cancellationToken = default) =>
        Peers().HostAsync(address, port, name, cancellationToken);

    [JsonRpcMethod("collaboration/peer/join")]
    public Task<HostedSessionDto> JoinPeerAsync(string link, string destination, string name, CancellationToken cancellationToken = default) =>
        Peers().JoinAsync(link, destination, name, cancellationToken);

    private PeerProjectWorkspace Peers() => workspace.PeerProjects ?? throw new InvalidOperationException("Desktop collaboration is unavailable.");

    [JsonRpcMethod("collaboration/steam/status")]
    public SteamRuntimeStatus SteamStatus() => SteamPeerRelay.Status();

    [JsonRpcMethod("collaboration/steam/host")]
    public Task<HostedSessionDto> HostSteamAsync(string name, CancellationToken cancellationToken = default) => Peers().HostSteamAsync(name, cancellationToken);

    [JsonRpcMethod("collaboration/steam/join")]
    public Task<HostedSessionDto> JoinSteamAsync(string link, string destination, string name, CancellationToken cancellationToken = default) =>
        Peers().JoinSteamAsync(link, destination, name, cancellationToken);

    [JsonRpcMethod("collaboration/copy")]
    public async Task CreateIndependentCopyAsync(string destination, CancellationToken cancellationToken = default)
    {
        var root = workspace.Projects.ProjectRoot ?? throw new InvalidOperationException("Open a project first.");
        if (!workspace.UsesCustomFileService)
        {
            await RetainedProjectCopies.CreateIndependentAsync(root, destination, cancellationToken);
            return;
        }
        destination = Path.GetFullPath(destination);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (destination.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, comparison))
            throw new IOException("Choose a folder outside the original project.");
        if (await workspace.FileService.DirectoryExistsAsync(destination) || await workspace.FileService.ExistsAsync(destination))
            throw new IOException("Choose a new folder for the independent project.");
        var archivePath = Path.Combine(Path.GetTempPath(), ".novalist-copy-" + Guid.NewGuid().ToString("N") + ".zip");
        var fileSystem = workspace.SyncFileSystem;
        try
        {
            await using var archive = new FileStream(archivePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            await ProjectCheckpoint.CreateAsync(root, archive, () => ProjectContentSelection.Read(root, fileSystem), cancellationToken, fileSystem);
            archive.Position = 0;
            await ProjectCheckpoint.InstallAsync(archive, destination, RetainedProjectCopies.FreeSpace(destination), cancellationToken, fileSystem);
            var manifestPath = SharedProjectPath.Resolve(destination, ".novalist/project.json");
            if (System.Text.Json.Nodes.JsonNode.Parse(await workspace.FileService.ReadTextAsync(manifestPath))
                is System.Text.Json.Nodes.JsonObject metadata)
            {
                metadata["id"] = Guid.NewGuid().ToString("D");
                metadata["createdAt"] = DateTime.UtcNow;
                cancellationToken.ThrowIfCancellationRequested();
                await workspace.FileService.WriteTextAsync(manifestPath,
                    metadata.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
        }
        finally
        {
            File.Delete(archivePath);
        }
    }


    [JsonRpcMethod("collaboration/acquireField")]
    public Task<SharedFieldFocus> AcquireFieldAsync(Guid sessionId, Guid itemId, Guid focusId, CancellationToken cancellationToken = default) =>
        workspace.AcquireSharedFieldAsync(sessionId, itemId, focusId, cancellationToken);

    [JsonRpcMethod("collaboration/writeField")]
    public Task WriteFieldAsync(Guid sessionId, Guid itemId, Guid focusId, string value, CancellationToken cancellationToken = default) =>
        workspace.WriteSharedFieldAsync(sessionId, itemId, focusId, value, cancellationToken);

    [JsonRpcMethod("collaboration/renewField")]
    public async Task<FieldFocusResult?> RenewFieldAsync(Guid sessionId, Guid itemId, Guid focusId, CancellationToken cancellationToken = default)
    {
        var field = await workspace.RequireEditableSharedFieldAsync(sessionId, itemId, focusId);
        return await field.Session.RenewFieldAsync(field.Lease, cancellationToken);
    }

    [JsonRpcMethod("collaboration/recoverField")]
    public Task<string> RecoverFieldAsync(Guid sessionId, Guid itemId, Guid focusId, string value, CancellationToken cancellationToken = default) =>
        workspace.RecoverSharedFieldAsync(sessionId, itemId, focusId, value, cancellationToken);

    [JsonRpcMethod("collaboration/releaseField")]
    public Task<bool> ReleaseFieldAsync(Guid sessionId, Guid itemId, Guid focusId, CancellationToken cancellationToken = default)
    {
        var field = workspace.RequireSharedField(sessionId, itemId, focusId);
        return field.Session.ReleaseFieldAsync(field.Lease, cancellationToken);
    }

    [JsonRpcMethod("collaboration/presence")]
    public Task PublishPresenceAsync(Guid sessionId, Guid itemId, Guid viewId, CursorSelection? selection, bool active, CancellationToken cancellationToken = default) =>
        workspace.HostedProjects?.IsActive == true ? Hosted().PublishPresenceAsync(sessionId, itemId, viewId, selection, active, cancellationToken) :
            Peers().PublishPresenceAsync(sessionId, itemId, viewId, selection, active, cancellationToken);

    [JsonRpcMethod("collaboration/participants")]
    public IReadOnlyList<SharedParticipantDto> Participants(Guid sessionId) => workspace.DescribeSharedParticipants(
        workspace.CollaborationParticipants(sessionId) ?? throw new InvalidOperationException("This collaboration session is no longer active."));

    [JsonRpcMethod("collaboration/readScene")]
    public async Task<byte[]> ReadSceneAsync(Guid sessionId, Guid itemId, CancellationToken cancellationToken = default)
        => (await workspace.RequireSharedScenes(sessionId).ReadAsync(itemId, cancellationToken)).State;

    [JsonRpcMethod("collaboration/writeScene")]
    public Task WriteSceneAsync(Guid sessionId, Guid itemId, byte[] update, CancellationToken cancellationToken = default)
        => workspace.WriteSharedDocumentAsync(sessionId, itemId, update, cancellationToken);
}
#endif
