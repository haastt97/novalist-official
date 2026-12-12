#if NOVALIST_COLLABORATION
using StreamJsonRpc;

namespace Novalist.Backend.Rpc;

internal sealed class ProjectSyncRpc(ProjectSyncWorkspace sync)
{
    [JsonRpcMethod("projectSync/status")]
    public Task<ProjectSyncWorkspace.Status> StatusAsync(CancellationToken ct) => sync.GetStatusAsync(ct);

    [JsonRpcMethod("projectSync/addresses")]
    public string[] Addresses() => ProjectSyncWorkspace.LocalAddresses();

    [JsonRpcMethod("projectSync/enable")]
    public Task<ProjectSyncWorkspace.Status> EnableAsync(string mode, string? folder, string? address, CancellationToken ct) =>
        sync.EnableAsync(mode, folder, address, ct);

    [JsonRpcMethod("projectSync/pairingCode")]
    public Task<string> PairingCodeAsync(CancellationToken ct) => sync.PairingCodeAsync(ct);

    [JsonRpcMethod("projectSync/join")]
    public Task<ProjectSyncWorkspace.SyncResult> JoinAsync(string mode, string? folder, string? code, string destination, CancellationToken ct) =>
        sync.JoinAsync(mode, folder, code, destination, ct);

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
    public Task<ProjectSyncWorkspace.SyncResult> ResolveAsync(Guid? version, Guid[] expectedHeads, CancellationToken ct) =>
        sync.ResolveAsync(version, expectedHeads, ct);

    [JsonRpcMethod("projectSync/repair")]
    public Task<ProjectSyncWorkspace.Status> RepairAsync(string? address, string? code, CancellationToken ct) =>
        sync.RepairAsync(address, code, ct);

    [JsonRpcMethod("projectSync/disable")]
    public Task<ProjectSyncWorkspace.Status> DisableAsync(CancellationToken ct) => sync.DisableAsync(ct);
}
#endif
