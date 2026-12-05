#if NOVALIST_COLLABORATION
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Novalist.Sync.Client;
using Novalist.Sync.Client.UserSync;

namespace Novalist.Backend;

internal sealed partial class ProjectSyncWorkspace(
    Workspace workspace, ICollaborationCredentials credentials, Func<string[]>? localAddresses = null,
    GoogleDriveAccount? googleAccount = null) : IAsyncDisposable
{
    private const string HostMode = "devices";
    private const string PairedMode = "paired";
    private const string FolderMode = "folder";
    private readonly string settings = Path.Combine(workspace.SettingsDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Novalist"), "ProjectSync");
    private readonly Dictionary<Guid, PeerSyncHost> hosts = [];
    private readonly Dictionary<string, FolderUserSyncStore> cloudStores = new(StringComparer.Ordinal);

    internal sealed record Link(Guid Id, string Mode, string? Folder, Guid? Baseline, string? Address = null, int Port = 0, string? BaselineLocalHash = null, bool PendingJoin = false, string? AccountId = null, string? CloudName = null, bool PendingSetup = false, string? PendingContentHash = null, bool PendingFolderCreation = false);
    internal sealed record Status(string? Mode, string? Folder, string State, Guid[]? Versions = null, string? RecoveryPath = null);
    internal sealed record SyncResult(Status Status, ProjectStateDto? Project = null);

    internal Task<Status> GetStatusAsync(CancellationToken ct) =>
        GetStatusAsync(workspace.Projects.ProjectRoot, ct);

    private async Task<Status> GetStatusAsync(string? root, CancellationToken ct)
    {
        var link = root is null ? null : await ReadLinkAsync(root, ct);
        if (link is null) return new(null, null, "disabled");
        if (!IsSupportedMode(link.Mode)) return new(null, null, "unavailable");
        return link.PendingJoin ? new(null, null, "disabled") : View(link, link.PendingSetup ? "setup-pending" : "ready");
    }

    internal async Task<Status> EnableAsync(string mode, string? folder, string? address, CancellationToken ct, string? accountId = null)
    {
        workspace.RequireNoSharedSession();
        var root = CurrentRoot();
        if (mode == GoogleMode) return await EnableAccountAsync(root, accountId, ct);
        if (await ReadLinkAsync(root, ct) is not null)
            throw new InvalidOperationException("Turn off the current sync setup before choosing another one.");
        var link = new Link(Guid.NewGuid(), mode, null, null);
        if (mode == HostMode)
        {
            var endpoint = ParseLocalAddress(address);
            var identity = PeerSyncHostIdentity.Create();
            var revisionFolder = HostFolder(link);
            Directory.CreateDirectory(revisionFolder);
            await WriteSecretAsync(link, identity, ct);
            await using var capture = await CaptureAsync(root, ct);
            var store = new FolderUserSyncStore(revisionFolder);
            var published = await PublishAsync(store, capture, null, ct);
            var host = PeerSyncHost.Start(store, new IPEndPoint(endpoint, 0), identity);
            try
            {
                link = link with { Address = endpoint.ToString(), Port = host.Endpoint.Port, Baseline = published.Id };
                await SaveLinkAsync(root, link, ct);
            }
            catch { await host.DisposeAsync(); throw; }
            hosts.Add(link.Id, host);
        }
        else
        {
            var parent = await CloudFolderAsync(mode, folder, root);
            var name = SafeFolderName(workspace.Projects.CurrentProject?.Name ?? "Project");
            var destination = Path.Combine(parent, $"{name} ({link.Id.ToString("N")[..8]} Novalist Sync)");
            link = link with { Folder = destination };
            await using var capture = await CaptureAsync(root, ct);
            await workspace.FileService.CreateDirectoryAsync(destination);
            var published = await PublishAsync(CloudStore(destination), capture, null, ct);
            link = link with { Baseline = published.Id };
            await SaveLinkAsync(root, link, ct);
        }
        return View(link, "uploaded");
    }

    internal async Task<string> PairingCodeAsync(CancellationToken ct)
    {
        var link = await RequireLinkAsync(CurrentRoot(), ct);
        if (link.Mode != HostMode) throw new InvalidOperationException("Open the project on the device that set up device sync.");
        var host = await StartHostAsync(link, ct);
        return host.CreatePairingCode(ParseLocalAddress(link.Address));
    }

    internal async Task<SyncResult> JoinAsync(string mode, string? folder, string? code, string destination, CancellationToken ct, string? accountId = null)
    {
        workspace.RequireNoSharedSession();
        var root = WorkingCopyPath(destination, mustBeEmpty: null);
        var link = await ReadLinkAsync(root, ct);
        if (link is { PendingJoin: false })
            throw new InvalidOperationException("This folder already has a sync setup. Open it from the bookshelf.");
        if (link is null) _ = WorkingCopyPath(root, mustBeEmpty: true);
        var requested = mode == GoogleMode ? await SelectAccountLinkAsync(folder, accountId, ct) :
            new Link(Guid.NewGuid(), mode, mode == PairedMode ? null : await CloudFolderAsync(mode, folder, root), null, PendingJoin: true);
        if (link is not null && (link.Mode != mode || link.Folder != requested.Folder || link.AccountId != requested.AccountId))
            throw new InvalidOperationException("Resume with the original sync storage, or choose another local folder.");

        if (link is null)
        {
            link = requested;
            if (mode == PairedMode)
            {
                if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("Scan or paste the pairing code.");
                var access = await PeerSyncClient.PairAsync(code.Trim(), ct);
                await WriteSecretAsync(link, access, CancellationToken.None);
                await SaveLinkAsync(root, link, CancellationToken.None);
            }
        }

        var store = await GetStoreAsync(link, root, ct);
        var revisions = await store.ListAsync(ct);
        var decision = UserSyncHistory.Decide(revisions, null, null);
        var installed = File.Exists(Path.Combine(root, ".novalist", "project.json"));
        var incoming = installed ? revisions.SingleOrDefault(revision => revision.Id == link.Baseline) : decision.RemoteRevision;
        if (incoming is null || (!installed && decision.Action != UserSyncAction.Pull))
            throw new InvalidOperationException("Choose a sync folder with one current project version. If a first upload is underway, try again once it finishes.");
        if (installed) await VerifyInstalledIdentityAsync(store, incoming, root, ct);
        else
        {
            await SaveLinkAsync(root, link with { Baseline = incoming.Id }, ct);
            await InstallAsync(store, incoming, root, ct);
        }
        var project = await workspace.OpenProjectAsync(root);
        if (installed)
            await SaveLinkAsync(root, link with { Baseline = incoming.Id, PendingJoin = false, BaselineLocalHash = null }, CancellationToken.None);
        else await RememberInstalledAsync(root, link with { PendingJoin = false }, incoming.Id);
        return new(View(link, "downloaded"), project);
    }

    internal async Task<SyncResult> SyncAsync(CancellationToken ct)
    {
        workspace.RequireNoSharedSession();
        var root = CurrentRoot();
        var link = await RequireLinkAsync(root, ct);
        if (link.Mode != GoogleMode) return await SyncCoreAsync(root, link, ct);
        if (!activeDriveSyncs.TryAdd(link.Id, 0))
            throw new InvalidOperationException("Google Drive is already syncing this project.");
        try { return await SyncCoreAsync(root, link, ct); }
        finally { activeDriveSyncs.TryRemove(link.Id, out _); }
    }

    private async Task<SyncResult> SyncCoreAsync(string root, Link link, CancellationToken ct)
    {
        var epoch = workspace.Coordinator?.Epoch;
        var store = await GetStoreAsync(link, root, ct);
        var versions = await RunSyncStorageAsync(link, () => store.ListAsync(ct));
        await EnsureDriveSyncCurrentAsync(root, link, epoch, ct);
        await using var capture = await CaptureAsync(root, ct);
        var contentHash = await UserSyncCheckpoint.GetContentHashAsync(capture, ct);
        var decision = Decide(versions, link, contentHash);
        switch (decision.Action)
        {
            case UserSyncAction.Upload:
                var published = await RunSyncStorageAsync(link, () => PublishAsync(store, capture, link.Baseline, ct));
                await EnsureDriveSyncCurrentAsync(root, link, epoch, ct);
                // The upload published the captured working copy. A later local edit stays
                // on disk and will be compared with this exact revision on the next run.
                await SaveLinkAsync(root, link with { Baseline = published.Id, BaselineLocalHash = null }, CancellationToken.None);
                return new(View(link, "uploaded"));
            case UserSyncAction.Pull:
                return await PullAsync(decision.RemoteRevision!);
            case UserSyncAction.Conflict:
                return new(View(link, "conflict") with { Versions = UserSyncHistory.Heads(versions).Select(revision => revision.Id).ToArray() });
            default:
                if (decision.RemoteRevision is { } matching && matching.Id != link.Baseline)
                    await SaveLinkAsync(root, link with { Baseline = matching.Id, BaselineLocalHash = null }, ct);
                return new(View(link, "current"));
        }

        async Task<SyncResult> PullAsync(UserSyncRevision incoming)
        {
            var staged = link.Mode == GoogleMode
                ? await RunSyncStorageAsync(link, () => OpenArchiveAsync(store, incoming.Id, ct))
                : null;
            SyncResult result;
            await using (staged)
            {
                await EnsureDriveSyncCurrentAsync(root, link, epoch, ct);
                result = workspace.Coordinator is { } coordinator
                    ? await coordinator.RunAsync("projectSync/run", ApplyAsync)
                    : await ApplyAsync();
            }
            return result;

            async Task<SyncResult> ApplyAsync()
            {
                if (CurrentRoot() != root)
                    throw new InvalidOperationException("The project changed while sync was waiting. Open it and retry.");
                if (staged is null) await InstallAsync(store, incoming, root, ct, contentHash);
                else
                {
                    await EnsureDriveSyncCurrentAsync(root, link, epoch, ct);
                    await InstallAsync(staged, incoming, root, ct, contentHash);
                }
                var project = await workspace.OpenProjectAsync(root);
                await RememberInstalledAsync(root, link, incoming.Id);
                return new(View(link, "downloaded"), project);
            }
        }
    }

    internal async Task<SyncResult> ResolveAsync(Guid? version, Guid[] expectedHeads, CancellationToken ct)
    {
        workspace.RequireNoSharedSession();
        var root = CurrentRoot();
        var link = await RequireLinkAsync(root, ct);
        if (link.Mode == GoogleMode && activeDriveSyncs.ContainsKey(link.Id))
            throw new InvalidOperationException("Google Drive is already syncing this project.");
        var store = await GetStoreAsync(link, root, ct);
        var versions = await store.ListAsync(ct);
        var heads = UserSyncHistory.Heads(versions);
        if (!heads.Select(head => head.Id).ToHashSet().SetEquals(expectedHeads))
            throw new IOException("The available versions changed. Sync again to review them.");
        await using var capture = await CaptureAsync(root, ct);
        var currentHash = await UserSyncCheckpoint.GetContentHashAsync(capture, ct);
        if (Decide(versions, link, currentHash).Action != UserSyncAction.Conflict)
            throw new InvalidOperationException("These copies are no longer in conflict. Sync again.");
        var selected = version is null ? null : heads.SingleOrDefault(head => head.Id == version)
            ?? throw new InvalidOperationException("That version is unavailable. Sync again to review the available versions.");
        var primary = selected ?? heads[0];
        await using var incoming = selected is null ? null : await OpenArchiveAsync(store, selected.Id, ct);
        var retained = incoming ?? capture;
        if (selected is not null)
        {
            await UserSyncCheckpoint.VerifyAsync(selected, retained, ct);
            await VerifyProjectIdentityAsync(retained, root, ct);
        }
        var resolved = (await UserSyncCheckpoint.DescribeAsync(retained, primary.Id, ct)) with
        {
            ResolvedParents = heads.Where(head => head.Id != primary.Id).Select(head => head.Id).ToArray()
        };
        string? recovery = null;
        if (selected is not null)
        {
            recovery = Path.Combine(settings, "Recovered", Guid.NewGuid().ToString("N"));
            capture.Position = 0;
            await ProjectCheckpoint.InstallAsync(capture, recovery, long.MaxValue, ct);
        }
        retained.Position = 0;
        await store.PublishAsync(resolved, retained, ct);
        ProjectStateDto? project = null;
        if (selected is not null)
        {
            await InstallAsync(store, resolved, root, ct, currentHash);
            project = await workspace.OpenProjectAsync(root);
            await RememberInstalledAsync(root, link, resolved.Id);
        }
        else await SaveLinkAsync(root, link with { Baseline = resolved.Id, BaselineLocalHash = null }, CancellationToken.None);
        return new(View(link, selected is null ? "uploaded" : "downloaded") with { RecoveryPath = recovery }, project);
    }

    private static UserSyncDecision Decide(IReadOnlyList<UserSyncRevision> versions, Link link, string localHash)
    {
        // Native project opening may normalize metadata. A subsequent upload
        // should represent an edit on this device instead of that normalization.
        var comparable = localHash == link.BaselineLocalHash
            ? versions.SingleOrDefault(revision => revision.Id == link.Baseline)?.ContentHash ?? localHash
            : localHash;
        return UserSyncHistory.Decide(versions, link.Baseline, comparable);
    }

    private async Task RememberInstalledAsync(string root, Link link, Guid revision)
    {
        await using var local = await CaptureAsync(root, CancellationToken.None);
        var hash = await UserSyncCheckpoint.GetContentHashAsync(local, CancellationToken.None);
        await SaveLinkAsync(root, link with { Baseline = revision, BaselineLocalHash = hash }, CancellationToken.None);
    }

    internal async Task<Status> RepairAsync(string? address, string? code, CancellationToken ct)
    {
        var root = CurrentRoot();
        var link = await RequireLinkAsync(root, ct);
        if (link.Mode == HostMode)
        {
            var nextAddress = ParseLocalAddress(address);
            if (link.Address == nextAddress.ToString())
            {
                await StartHostAsync(link, ct);
                return View(link, "ready");
            }
            var identity = await ReadSecretAsync<PeerSyncHostIdentity>(link, ct);
            var host = PeerSyncHost.Start(new FolderUserSyncStore(HostFolder(link)),
                new IPEndPoint(nextAddress, 0), identity);
            try
            {
                await SaveLinkAsync(root, link with { Address = nextAddress.ToString(), Port = host.Endpoint.Port }, ct);
            }
            catch { await host.DisposeAsync(); throw; }
            if (hosts.Remove(link.Id, out var previous)) await previous.DisposeAsync();
            hosts.Add(link.Id, host);
        }
        else if (link.Mode == PairedMode)
        {
            if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("Scan or paste a new pairing code.");
            var stored = await ReadSecretAsync<PeerSyncAccess>(link, ct);
            var updated = await PeerSyncClient.PairAsync(code.Trim(), ct);
            if (!string.Equals(stored.Fingerprint, updated.Fingerprint, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("This code is for a different sync host. Use a new code from the device that set up this project.");
            var revisions = await new PeerSyncClient(updated).ListAsync(ct);
            if (!revisions.Any(revision => revision.Id == link.Baseline))
                throw new IOException("The host does not have this project’s revision history.");
            await WriteSecretAsync(link, updated, ct);
        }
        else throw new InvalidOperationException("Device pairing is available for My devices sync.");
        return View(link, "ready");
    }

    internal async Task<Status> DisableAsync(CancellationToken ct)
    {
        var root = CurrentRoot();
        var link = await ReadLinkAsync(root, ct);
        if (link is null || link.PendingJoin && IsSupportedMode(link.Mode))
            throw new InvalidOperationException("There is no project sync setup to turn off.");
        if (hosts.Remove(link.Id, out var host)) await host.DisposeAsync();
        if (link.Mode is HostMode or PairedMode) await credentials.RemoveAsync(SecretKey(link), ct);
        if (link.Folder is { } folder && cloudStores.Remove(folder)) workspace.ReleaseSyncStoragePath(folder);
        File.Delete(LinkPath(root));
        return new(null, null, "disabled");
    }

    private async Task<PeerSyncHost> StartHostAsync(Link link, CancellationToken ct)
    {
        if (hosts.TryGetValue(link.Id, out var existing)) return existing;
        var identity = await ReadSecretAsync<PeerSyncHostIdentity>(link, ct);
        var host = PeerSyncHost.Start(new FolderUserSyncStore(HostFolder(link)),
            new IPEndPoint(ParseLocalAddress(link.Address), link.Port), identity);
        hosts.Add(link.Id, host);
        return host;
    }

    private async Task<IUserSyncStore> GetStoreAsync(Link link, string root, CancellationToken ct)
    {
        if (link.Mode == PairedMode) return new PeerSyncClient(await ReadSecretAsync<PeerSyncAccess>(link, ct));
        if (link.Mode == GoogleMode) return GetAccountStore(link);
        if (link.Mode == HostMode)
        {
            await StartHostAsync(link, ct);
            return new FolderUserSyncStore(HostFolder(link));
        }
        return CloudStore(await CloudFolderAsync(link.Mode, link.Folder, root));
    }

    private static Status View(Link link, string state) => new(link.Mode, link.CloudName ?? link.Folder, state);
    private string CurrentRoot() => WorkingCopyPath(workspace.Projects.ProjectRoot
        ?? throw new InvalidOperationException("Open a project first."), mustBeEmpty: false);
    private string HostFolder(Link link) => Path.Combine(settings, "Devices", link.Id.ToString("N"));
    private string LinkPath(string root) => Path.Combine(settings, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root))) + ".json");
    private static string SecretKey(Link link) => "project-sync:" + link.Id.ToString("N");

    private static bool IsSupportedMode(string mode) => mode is HostMode or PairedMode or FolderMode or GoogleMode;

    private async Task<Link> RequireLinkAsync(string root, CancellationToken ct)
    {
        var link = await ReadLinkAsync(root, ct);
        if (link is not null && !IsSupportedMode(link.Mode))
            throw new InvalidOperationException("This sync setup is unavailable. Turn it off in Project sync to choose a different method.");
        return link is { PendingJoin: false, PendingSetup: false } ? link :
            throw new InvalidOperationException("Finish setting up sync for this project first.");
    }

    private async Task<Link?> ReadLinkAsync(string root, CancellationToken ct)
    {
        var path = LinkPath(root);
        if (!File.Exists(path)) return null;
        await using var input = File.OpenRead(path);
        var link = await JsonSerializer.DeserializeAsync<Link>(input, cancellationToken: ct)
            ?? throw new InvalidDataException("The saved sync setup is invalid.");
        // Older versions used the provider name for folders chosen through the file picker.
        return link.Mode is "icloud" or "google-drive" ? link with { Mode = FolderMode } : link;
    }

    private async Task SaveLinkAsync(string root, Link link, CancellationToken ct)
    {
        Directory.CreateDirectory(settings);
        var path = LinkPath(root);
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, link, cancellationToken: ct);
                stream.Flush(flushToDisk: true);
            }
            File.Move(staging, path, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    private Task WriteSecretAsync<T>(Link link, T value, CancellationToken ct) =>
        credentials.WriteAsync(SecretKey(link), JsonSerializer.Serialize(value), ct);

    private async Task<T> ReadSecretAsync<T>(Link link, CancellationToken ct) where T : class
    {
        var saved = await credentials.ReadAsync(SecretKey(link), ct);
        return (saved is null ? null : JsonSerializer.Deserialize<T>(saved)) ??
            throw new InvalidOperationException("This device cannot access its sync credentials. Unlock its credential store or set up sync again.");
    }

    internal static string[] LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(network => network.OperationalStatus == OperationalStatus.Up)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address).Where(IsPrivateLanAddress)
            .Select(address => address.ToString()).Distinct().Order(StringComparer.Ordinal).ToArray();

    private IPAddress ParseLocalAddress(string? selected) =>
        IPAddress.TryParse(selected, out var address) && (localAddresses?.Invoke() ?? LocalAddresses()).Contains(address.ToString())
            ? address : throw new InvalidOperationException("Choose this device’s current local network address.");

    private static bool IsPrivateLanAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || (bytes[0] == 192 && bytes[1] == 168) || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in hosts.Values) await host.DisposeAsync();
        hosts.Clear();
        foreach (var folder in cloudStores.Keys) workspace.ReleaseSyncStoragePath(folder);
        cloudStores.Clear();
    }
}
#endif
