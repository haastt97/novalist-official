#if NOVALIST_COLLABORATION
using System.Text.Json;
using System.Text.RegularExpressions;
using Novalist.Sync.Client;
using Novalist.Sync.Client.UserSync;

namespace Novalist.Backend;

internal sealed partial class ProjectSyncWorkspace
{
    private const string GoogleMode = "google-drive-account";
    private const string AppleMode = "icloud-account";
    private readonly SemaphoreSlim accountSetupGate = new(1, 1);
    private volatile DriveStore? lastDriveStore;
    private sealed record DriveStore(Guid LinkId, string AccountId, string Folder, IUserSyncStore Store);

    internal sealed record AppleDriveFolder(string Path, string AccountId);
    internal sealed record CloudProviderOptions(bool GoogleAvailable, GoogleDriveUser? GoogleAccount, bool AppleAvailable);
    internal sealed record CloudProjectChoice(string Id, string Name);

    internal static Func<CancellationToken, Task<AppleDriveFolder>>? AppleResolver(bool supported,
        Func<string, object, CancellationToken, Task<JsonElement>> request) =>
        supported ? async ct =>
        {
            var info = await request("collaboration/icloudFolder", new { }, ct);
            return info.Deserialize<AppleDriveFolder>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new IOException("iCloud Drive is unavailable.");
        } : null;

    private static bool IsAccountMode(string mode) => mode is GoogleMode or AppleMode;
    private bool SupportsApple => appleFolder is not null;

    internal async Task<CloudProviderOptions> CloudProvidersAsync(CancellationToken ct) =>
        new(googleAccount?.IsConfigured == true, googleAccount is null ? null : await googleAccount.GetUserAsync(ct), SupportsApple);

    internal Task<GoogleDriveUser> ConnectGoogleAsync(CancellationToken ct) =>
        RequireGoogle().ConnectAsync(ct);

    internal Task DisconnectGoogleAsync(CancellationToken ct) =>
        RequireGoogle().DisconnectAsync(ct);

    internal async Task<IReadOnlyList<CloudProjectChoice>> ListCloudProjectsAsync(string mode, string? accountId, CancellationToken ct)
    {
        if (mode == GoogleMode)
        {
            var drive = await ConfirmGoogleAccountAsync(accountId, ct);
            return (await drive.ListProjectsAsync(ct))
                .Select(project => new CloudProjectChoice(project.Id, project.Name)).ToArray();
        }
        if (mode != AppleMode) throw new ArgumentException("Choose a cloud account provider.");
        var folder = await ResolveAppleAsync(ct);
        return (await AppleProjectNamesAsync(folder, ct))
            .Order(StringComparer.CurrentCultureIgnoreCase)
            .Select(name => AppleProjectName().Match(name))
            .Where(match => match.Success)
            .Select(match => new CloudProjectChoice(match.Value, match.Groups["title"].Value))
            .ToArray();
    }

    private async Task<Status> EnableAccountAsync(string mode, string root, string? accountId, CancellationToken ct)
    {
        await accountSetupGate.WaitAsync(ct);
        try
        {
            var link = await ReadLinkAsync(root, ct);
            if (link is not null && (!link.PendingSetup || link.Mode != mode))
                throw new InvalidOperationException("Turn off the current sync setup before choosing another one.");
            if (mode == AppleMode)
            {
                if (link is null)
                {
                    link = await CreateAppleLinkAsync(root, ct);
                    await SaveLinkAsync(root, link, CancellationToken.None);
                }
            }
            else
            {
                var drive = await ConfirmGoogleAccountAsync(accountId, ct);
                if (link is not null && link.AccountId != accountId)
                    throw new InvalidOperationException("Reconnect the Google account used to start this sync setup.");
                if (link is null)
                {
                    var label = SafeFolderName(workspace.Projects.CurrentProject?.Name ?? "Project");
                    var folder = await drive.ReserveProjectFolderAsync(ct);
                    link = new(Guid.NewGuid(), GoogleMode, folder, null, AccountId: accountId,
                        CloudName: label, PendingSetup: true, PendingFolderCreation: true);
                    await SaveLinkAsync(root, link, CancellationToken.None);
                }
                if (link.PendingFolderCreation)
                {
                    var project = await drive.EnsureProjectFolderAsync(
                        link.Folder ?? throw new InvalidDataException("The saved cloud project is invalid."),
                        link.CloudName ?? throw new InvalidDataException("The saved cloud project has no name."), ct);
                    link = link with { CloudName = project.Name, PendingFolderCreation = false };
                    await SaveLinkAsync(root, link, CancellationToken.None);
                }
            }
            var store = await GetAccountStoreAsync(link, root, ct);
            var revisions = await store.ListAsync(ct);
            var heads = UserSyncHistory.Heads(revisions);
            if (heads.Count > 1) throw new IOException("The cloud project already has different versions. Open it as a separate local copy.");
            Guid baseline;
            if (heads.Count == 1)
            {
                var initial = revisions.SingleOrDefault(revision => revision.Id == link.Baseline)
                    ?? throw new IOException("This cloud folder already contains a different initial revision. Cancel setup or open it as a separate copy.");
                await VerifyInstalledIdentityAsync(store, initial, root, link, ct);
                baseline = initial.Id;
            }
            else
            {
                await using var capture = await CaptureAsync(root, ct);
                var revision = AttributeRevision(await UserSyncCheckpoint.DescribeAsync(capture, null, ct), link);
                // Store the initial revision before uploading. A retry must never
                // adopt a later revision as a baseline it has not applied.
                if (link.PendingContentHash is { } original && original != revision.ContentHash)
                    throw new IOException("The working copy changed before the initial upload completed. Wait for the original upload to appear, or cancel setup and start again.");
                baseline = link.Baseline ?? revision.Id;
                link = link with { Baseline = baseline, PendingContentHash = revision.ContentHash };
                await SaveLinkAsync(root, link, CancellationToken.None);
                capture.Position = 0;
                await store.PublishAsync(revision with { Id = baseline }, capture, ct);
            }
            link = link with { Baseline = baseline, PendingSetup = false, PendingContentHash = null };
            await SaveLinkAsync(root, link, CancellationToken.None);
            return View(link, "uploaded");
        }
        finally { accountSetupGate.Release(); }
    }

    private async Task<Link> CreateAppleLinkAsync(string root, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var label = SafeFolderName(workspace.Projects.CurrentProject?.Name ?? "Project");
        var folder = await ResolveAppleAsync(ct);
        var name = $"{label} ({id.ToString("N")[..8]} Novalist Sync)";
        var path = AppleProjectPath(folder.Path, name, root);
        await workspace.FileService.CreateDirectoryAsync(path);
        return new(id, AppleMode, name, null, AccountId: folder.AccountId, CloudName: label, PendingSetup: true);
    }

    private async Task<Link> SelectAccountLinkAsync(string mode, string? id, string? accountId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Choose a project from your cloud storage.");
        if (mode == GoogleMode)
        {
            var drive = await ConfirmGoogleAccountAsync(accountId, ct);
            var project = (await drive.ListProjectsAsync(ct))
                .SingleOrDefault(candidate => candidate.Id == id)
                ?? throw new IOException("That project is unavailable in this Google Drive account.");
            return new(Guid.NewGuid(), mode, id, null, PendingJoin: true, AccountId: accountId, CloudName: project.Name);
        }
        var folder = await ResolveAppleAsync(ct);
        var match = AppleProjectName().Match(id);
        if (!match.Success || !await AppleProjectExistsAsync(folder, id, ct))
            throw new IOException("That project is unavailable in this iCloud Drive account.");
        return new(Guid.NewGuid(), mode, id, null, PendingJoin: true, AccountId: folder.AccountId, CloudName: match.Groups["title"].Value);
    }

    private async Task<IUserSyncStore> GetAccountStoreAsync(Link link, string root, CancellationToken ct)
    {
        var location = link.Folder ?? throw new InvalidDataException("The saved cloud project is invalid.");
        var account = link.AccountId ?? throw new InvalidDataException("The saved cloud account is invalid.");
        if (link.Mode == GoogleMode)
        {
            // Keep one link's bounded header cache. Each listing still refreshes Drive
            // metadata and each request gets its token from the account provider.
            if (lastDriveStore is { } cached && cached.LinkId == link.Id &&
                cached.AccountId == account && cached.Folder == location)
                return cached.Store;
            var store = RequireGoogle().Open(account).OpenProject(location);
            lastDriveStore = new(link.Id, account, location, store);
            return store;
        }

        var folder = await ResolveAppleAsync(ct, account);
        if (!AppleProjectName().IsMatch(location)) throw new InvalidDataException("The saved iCloud project folder is invalid.");
        var path = AppleProjectPath(folder.Path, location, root);
        if (!await AppleProjectExistsAsync(folder, location, ct))
            throw new IOException("The project folder is unavailable in iCloud Drive.");
        return appleFiles is { } files
            ? new FolderUserSyncStore(path, new AppleAccountSyncFolder(path, location, account, files))
            : new FolderUserSyncStore(path);
    }

    private async Task<IEnumerable<string>> AppleProjectNamesAsync(AppleDriveFolder folder, CancellationToken ct)
    {
        var physical = (await workspace.FileService.GetDirectoriesAsync(folder.Path)).Select(Path.GetFileName).OfType<string>();
        return appleFiles is null ? physical :
            physical.Concat(await appleFiles.List(folder.AccountId, null, ct)).Distinct(StringComparer.Ordinal);
    }

    private async Task<bool> AppleProjectExistsAsync(AppleDriveFolder folder, string name, CancellationToken ct) =>
        await workspace.FileService.DirectoryExistsAsync(SharedProjectPath.Resolve(folder.Path, name)) ||
        appleFiles is not null && (await appleFiles.List(folder.AccountId, null, ct)).Contains(name, StringComparer.Ordinal);

    private static string AppleProjectPath(string provider, string name, string root)
    {
        if (IsWithin(root, provider) || IsWithin(provider, root))
            throw new IOException("Choose a local working copy outside the iCloud sync folder.");
        return SharedProjectPath.Resolve(provider, name);
    }

    private GoogleDriveAccount RequireGoogle() =>
        googleAccount is { IsConfigured: true } account ? account :
            throw new InvalidOperationException("This build has no Google Drive browser sign-in configuration.");

    private async Task<AppleDriveFolder> ResolveAppleAsync(CancellationToken ct, string? expectedAccount = null)
    {
        if (appleFolder is null) throw new PlatformNotSupportedException("iCloud Drive setup is available on Apple devices.");
        var folder = await appleFolder(ct);
        if (string.IsNullOrWhiteSpace(folder.AccountId) || !Path.IsPathFullyQualified(folder.Path))
            throw new IOException("The iCloud Drive container is unavailable. Check your Apple Account and iCloud Drive settings.");
        if (expectedAccount is not null && folder.AccountId != expectedAccount)
            throw new InvalidOperationException("Sign in to the Apple Account used to set up this sync.");
        return folder;
    }

    [GeneratedRegex(@"^(?<title>[^/\\]+) \([0-9a-f]{8} Novalist Sync\)\z", RegexOptions.CultureInvariant)]
    private static partial Regex AppleProjectName();
    private async Task<GoogleDriveSyncStorage> ConfirmGoogleAccountAsync(string? accountId, CancellationToken ct)
    {
        var account = RequireGoogle();
        var user = await account.GetUserAsync(ct) ??
            throw new InvalidOperationException("Connect your Google Drive account first.");
        if (user.Id != accountId)
            throw new InvalidOperationException("The connected Google Drive account changed. Check the account and try again.");
        return account.Open(user.Id);
    }
}
#endif
