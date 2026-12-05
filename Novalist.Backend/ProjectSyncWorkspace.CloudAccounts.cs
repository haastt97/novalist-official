#if NOVALIST_COLLABORATION
using Novalist.Sync.Client.UserSync;

namespace Novalist.Backend;

internal sealed partial class ProjectSyncWorkspace
{
    private const string GoogleMode = "google-drive-account";
    private readonly SemaphoreSlim accountSetupGate = new(1, 1);

    internal sealed record CloudProviderOptions(bool GoogleAvailable, GoogleDriveUser? GoogleAccount);
    internal sealed record CloudProjectChoice(string Id, string Name);

    internal async Task<CloudProviderOptions> CloudProvidersAsync(CancellationToken ct) =>
        new(googleAccount?.IsConfigured == true, googleAccount is null ? null : await googleAccount.GetUserAsync(ct));

    internal Task<GoogleDriveUser> ConnectGoogleAsync(CancellationToken ct) =>
        RequireGoogle().ConnectAsync(ct);

    internal Task DisconnectGoogleAsync(CancellationToken ct) =>
        RequireGoogle().DisconnectAsync(ct);

    internal async Task<IReadOnlyList<CloudProjectChoice>> ListCloudProjectsAsync(string mode, string? accountId, CancellationToken ct)
    {
        if (mode != GoogleMode) throw new ArgumentException("Choose Google Drive account storage.");
        var drive = await ConfirmGoogleAccountAsync(accountId, ct);
        return (await drive.ListProjectsAsync(ct))
            .Select(project => new CloudProjectChoice(project.Id, project.Name)).ToArray();
    }

    private async Task<Status> EnableAccountAsync(string root, string? accountId, CancellationToken ct)
    {
        await accountSetupGate.WaitAsync(ct);
        try
        {
            var link = await ReadLinkAsync(root, ct);
            if (link is not null && (!link.PendingSetup || link.Mode != GoogleMode))
                throw new InvalidOperationException("Turn off the current sync setup before choosing another one.");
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
            var store = GetAccountStore(link);
            var revisions = await store.ListAsync(ct);
            var heads = UserSyncHistory.Heads(revisions);
            if (heads.Count > 1) throw new IOException("The cloud project already has different versions. Open it as a separate local copy.");
            Guid baseline;
            if (heads.Count == 1)
            {
                var initial = revisions.SingleOrDefault(revision => revision.Id == link.Baseline)
                    ?? throw new IOException("This cloud folder already contains a different initial revision. Cancel setup or open it as a separate copy.");
                await VerifyInstalledIdentityAsync(store, initial, root, ct);
                baseline = initial.Id;
            }
            else
            {
                await using var capture = await CaptureAsync(root, ct);
                var revision = await UserSyncCheckpoint.DescribeAsync(capture, null, ct);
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

    private async Task<Link> SelectAccountLinkAsync(string? id, string? accountId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Choose a project from your Google Drive.");
        var drive = await ConfirmGoogleAccountAsync(accountId, ct);
        var project = (await drive.ListProjectsAsync(ct))
            .SingleOrDefault(candidate => candidate.Id == id)
            ?? throw new IOException("That project is unavailable in this Google Drive account.");
        return new(Guid.NewGuid(), GoogleMode, id, null, PendingJoin: true, AccountId: accountId, CloudName: project.Name);
    }

    private IUserSyncStore GetAccountStore(Link link)
    {
        var location = link.Folder ?? throw new InvalidDataException("The saved cloud project is invalid.");
        var account = link.AccountId ?? throw new InvalidDataException("The saved cloud account is invalid.");
        return RequireGoogle().Open(account).OpenProject(location);
    }

    private GoogleDriveAccount RequireGoogle() =>
        googleAccount is { IsConfigured: true } account ? account :
            throw new InvalidOperationException("This build has no Google Drive browser sign-in configuration.");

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
