#if NOVALIST_COLLABORATION
using Novalist.Sync.Client.UserSync;
using StreamJsonRpc;

namespace Novalist.Backend.Rpc;

internal sealed class ProjectSyncRpc(ProjectSyncWorkspace sync)
{
    [JsonRpcMethod("projectSync/status")]
    public Task<ProjectSyncWorkspace.Status> StatusAsync(CancellationToken ct) => sync.GetStatusAsync(ct);

    [JsonRpcMethod("projectSync/addresses")]
    public string[] Addresses() => ProjectSyncWorkspace.LocalAddresses();

    [JsonRpcMethod("projectSync/cloudProviders")]
    public Task<ProjectSyncWorkspace.CloudProviderOptions> CloudProvidersAsync(CancellationToken ct) => sync.CloudProvidersAsync(ct);

    [JsonRpcMethod("projectSync/connectGoogle")]
    public Task<GoogleDriveUser> ConnectGoogleAsync(CancellationToken ct) => sync.ConnectGoogleAsync(ct);

    [JsonRpcMethod("projectSync/disconnectGoogle")]
    public Task DisconnectGoogleAsync(CancellationToken ct) => sync.DisconnectGoogleAsync(ct);

    [JsonRpcMethod("projectSync/cloudProjects")]
    public Task<IReadOnlyList<ProjectSyncWorkspace.CloudProjectChoice>> CloudProjectsAsync(string mode, string? accountId = null, CancellationToken ct = default) =>
        sync.ListCloudProjectsAsync(mode, accountId, ct);

    [JsonRpcMethod("projectSync/enable")]
    public Task<ProjectSyncWorkspace.Status> EnableAsync(string mode, string? folder, string? address, string? accountId = null, CancellationToken ct = default) =>
        sync.EnableAsync(mode, folder, address, ct, accountId);

    [JsonRpcMethod("projectSync/pairingCode")]
    public Task<string> PairingCodeAsync(CancellationToken ct) => sync.PairingCodeAsync(ct);

    [JsonRpcMethod("projectSync/join")]
    public Task<ProjectSyncWorkspace.SyncResult> JoinAsync(string mode, string? folder, string? code, string destination, string? accountId = null, CancellationToken ct = default) =>
        sync.JoinAsync(mode, folder, code, destination, ct, accountId);

    [JsonRpcMethod("projectSync/run")]
    public Task<ProjectSyncWorkspace.SyncResult> RunAsync(CancellationToken ct) => sync.SyncAsync(ct);

    [JsonRpcMethod("projectSync/review")]
    public Task<ProjectSyncWorkspace.SceneReview> ReviewAsync(Guid[] expectedHeads, CancellationToken ct) =>
        sync.ReviewAsync(expectedHeads, ct);

    [JsonRpcMethod("projectSync/reconcile")]
    public Task<ProjectSyncWorkspace.SyncResult> ReconcileAsync(
        Guid[] expectedHeads, string token, ProjectSyncWorkspace.SceneChoice[] choices, CancellationToken ct) =>
        sync.ReconcileAsync(expectedHeads, token, choices, ct);

    [JsonRpcMethod("projectSync/resolve")]
    public Task<ProjectSyncWorkspace.SyncResult> ResolveAsync(Guid? version, Guid[] expectedHeads, string wholeCopyToken, CancellationToken ct) =>
        sync.ResolveAsync(version, expectedHeads, wholeCopyToken, ct);

    [JsonRpcMethod("projectSync/repair")]
    public Task<ProjectSyncWorkspace.Status> RepairAsync(string? address, string? code, CancellationToken ct) =>
        sync.RepairAsync(address, code, ct);

    [JsonRpcMethod("projectSync/disable")]
    public Task<ProjectSyncWorkspace.Status> DisableAsync(CancellationToken ct) => sync.DisableAsync(ct);
}
#endif
