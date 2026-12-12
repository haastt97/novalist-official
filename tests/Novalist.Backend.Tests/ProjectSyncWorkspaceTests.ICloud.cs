using System.Text.Json;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Sync.Client;
using Novalist.Sync.Client.UserSync;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed partial class ProjectSyncWorkspaceTests
{
    private const string ICloudAccountMode = "icloud-account";

    [Fact]
    public async Task ICloudResolverUsesTheNativeHostContractAndRejectsAMissingContainer()
    {
        using var temporary = new TempDir();
        var cloud = temporary.Combine("iCloud Drive", "Novalist");
        var replies = new Queue<JsonElement>(
        [
            JsonSerializer.SerializeToElement(new { path = cloud, accountId = "apple-account" }),
            JsonSerializer.SerializeToElement<object?>(null)
        ]);
        Task<JsonElement> Request(string method, object parameters, CancellationToken cancellationToken)
        {
            Assert.Equal("collaboration/icloudFolder", method);
            Assert.Empty(JsonSerializer.SerializeToElement(parameters).EnumerateObject());
            Assert.Equal(Ct, cancellationToken);
            return Task.FromResult(replies.Dequeue());
        }

        Assert.Null(ProjectSyncWorkspace.AppleResolver(false, Request));
        Assert.Equal(2, replies.Count);
        var resolve = ProjectSyncWorkspace.AppleResolver(true, Request)!;
        Assert.Equal(new ProjectSyncWorkspace.AppleDriveFolder(cloud, "apple-account"), await resolve(Ct));
        var unavailable = await Assert.ThrowsAsync<IOException>(() => resolve(Ct));
        Assert.Contains("iCloud Drive is unavailable", unavailable.Message);
        Assert.Empty(replies);
    }

    [Fact]
    public async Task ICloudAccountIsAvailableOnlyWhenTheHostProvidesAnAppleResolver()
    {
        using var temporary = new TempDir();
        using var workspace = new Workspace(temporary.Combine("Settings"));
        await CreateNovelAsync(workspace, temporary.Path);
        await using var unavailable = new ProjectSyncWorkspace(workspace, new MemoryCredentials());
        var unavailableRpc = new ProjectSyncRpc(unavailable);
        Assert.False((await unavailableRpc.CloudProvidersAsync(Ct)).AppleAvailable);
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => unavailableRpc.CloudProjectsAsync(ICloudAccountMode, null, Ct));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => unavailableRpc.EnableAsync(ICloudAccountMode, null, null, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => unavailableRpc.CloudProjectsAsync("icloud", null, Ct));

        var resolverCalls = 0;
        await using var available = new ProjectSyncWorkspace(workspace, new MemoryCredentials(), appleFolder: _ =>
        {
            resolverCalls++;
            throw new UnauthorizedAccessException("Sign in to iCloud Drive in Settings.");
        });
        var availableRpc = new ProjectSyncRpc(available);
        Assert.True((await availableRpc.CloudProvidersAsync(Ct)).AppleAvailable);
        Assert.Equal(0, resolverCalls);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => availableRpc.CloudProjectsAsync(ICloudAccountMode, null, Ct));
        Assert.Equal(1, resolverCalls);
    }

    [Fact]
    public async Task ICloudPublishesToAVisibleProjectFolderAndAnotherProfileCanDiscoverJoinAndSyncIt()
    {
        using var temporary = new TempDir();
        var cloud = temporary.Combine("iCloud Drive", "Novalist");
        Directory.CreateDirectory(cloud);
        Directory.CreateDirectory(Path.Combine(cloud, "Unrelated files"));
        Directory.CreateDirectory(Path.Combine(cloud, "Unpublished (not-a-project Novalist Sync)"));
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        await using var ownerSync = new ProjectSyncWorkspace(owner, new MemoryCredentials(),
            appleFolder: _ => Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(cloud, "owner-device-account")));
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials(),
            appleFolder: _ => Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(cloud, "guest-device-account")));
        var ownerRpc = new ProjectSyncRpc(ownerSync);
        var guestRpc = new ProjectSyncRpc(guestSync);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);

        var enabled = await ownerRpc.EnableAsync(ICloudAccountMode, null, null, null, Ct);
        Assert.Equal("uploaded", enabled.State);
        Assert.Equal("Novel", enabled.Folder);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ownerSync.RepairAsync(null, null, Ct));
        var choice = Assert.Single(await guestRpc.CloudProjectsAsync(ICloudAccountMode, null, Ct));
        Assert.Equal("Novel", choice.Name);
        Assert.Matches(@"^Novel \([0-9a-f]{8} Novalist Sync\)$", choice.Id);
        var revisionsFolder = Path.Combine(cloud, choice.Id);
        var folderStore = new FolderUserSyncStore(revisionsFolder);
        Assert.Single(await folderStore.ListAsync(Ct));

        var localCopy = temporary.Combine("Guest working copy");
        var joined = await guestRpc.JoinAsync(ICloudAccountMode, choice.Id, null, localCopy, null, Ct);
        Assert.Equal("downloaded", joined.Status.State);
        Assert.Equal("Novel", joined.Status.Folder);
        Assert.Equal(localCopy, joined.Project?.ProjectPath);
        Assert.Equal("<p>Initial text</p>", await ReadAsync(guest, chapter, scene));
        Assert.Equal("current", (await guestRpc.RunAsync(Ct)).Status.State);

        await guest.Projects.WriteSceneContentAsync(chapter, scene, "<p>Edited on the second device</p>");
        Assert.Equal("uploaded", (await guestRpc.RunAsync(Ct)).Status.State);
        Assert.Equal("downloaded", (await ownerRpc.RunAsync(Ct)).Status.State);
        Assert.Equal("<p>Edited on the second device</p>", await ReadAsync(owner, chapter, scene));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ownerRpc.EnableAsync(ICloudAccountMode, null, null, null, Ct));

        Assert.Equal("disabled", (await guestRpc.DisableAsync(Ct)).State);
        Assert.Equal(2, (await folderStore.ListAsync(Ct)).Count);
        Assert.Equal("<p>Edited on the second device</p>", await ReadAsync(guest, chapter, scene));
    }

    [Theory]
    [InlineData(2)] // Before opening the store.
    [InlineData(3)] // After reading the archive, before installing it.
    public async Task ICloudRefusesToSyncOrCompleteAnInFlightJoinAfterTheAppleAccountChanges(int switchAt)
    {
        using var temporary = new TempDir();
        var cloud = temporary.Combine("iCloud Drive", "Novalist");
        Directory.CreateDirectory(cloud);
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        var ownerAccount = "account A";
        await using var ownerSync = new ProjectSyncWorkspace(owner, new MemoryCredentials(),
            appleFolder: _ => Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(cloud, ownerAccount)));
        var guestResolutions = 0;
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials(), appleFolder: _ =>
        {
            var account = ++guestResolutions < switchAt ? "account A" : "account B";
            return Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(cloud, account));
        });
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await ownerSync.EnableAsync(ICloudAccountMode, null, null, Ct);
        var choice = Assert.Single(await ownerSync.ListCloudProjectsAsync(ICloudAccountMode, null, Ct));

        // Apple can expose the same path after an account switch. The saved
        // identity must be checked independently of the filesystem path.
        ownerAccount = "account B";
        await owner.Projects.WriteSceneContentAsync(chapter, scene, "<p>Private to account A</p>");
        var wrongAccount = await Assert.ThrowsAsync<InvalidOperationException>(() => ownerSync.SyncAsync(Ct));
        Assert.Contains("Apple Account used to set up this sync", wrongAccount.Message);
        Assert.Single(Directory.GetFiles(Path.Combine(cloud, choice.Id), "*.nvsync"));

        var destination = temporary.Combine("Guest working copy");
        var switchedDuringJoin = await Assert.ThrowsAsync<InvalidOperationException>(
            () => guestSync.JoinAsync(ICloudAccountMode, choice.Id, null, destination, Ct));
        Assert.Contains("Apple Account used to set up this sync", switchedDuringJoin.Message);
        Assert.Equal(switchAt, guestResolutions);
        Assert.False(Directory.Exists(destination));
        Assert.Null(guest.Projects.ProjectRoot);
        Assert.Equal("<p>Private to account A</p>", await ReadAsync(owner, chapter, scene));

        ownerAccount = "account A";
        Assert.Equal("uploaded", (await ownerSync.SyncAsync(Ct)).Status.State);
    }

    [Fact]
    public async Task ICloudRejectsInvalidMissingAndDeauthorizedFolderSelections()
    {
        using var temporary = new TempDir();
        var cloud = temporary.Combine("iCloud Drive", "Novalist");
        Directory.CreateDirectory(cloud);
        using var workspace = new Workspace(temporary.Combine("Settings"));
        var permitted = true;
        var location = new ProjectSyncWorkspace.AppleDriveFolder(cloud, "account");
        await using var sync = new ProjectSyncWorkspace(workspace, new MemoryCredentials(), appleFolder: _ => permitted
            ? Task.FromResult(location) : throw new UnauthorizedAccessException("iCloud Drive was deauthorized."));
        var local = temporary.Combine("Local working copy");
        const string plausibleId = "Novel (abcd1234 Novalist Sync)";
        Directory.CreateDirectory(temporary.Combine("iCloud Drive", plausibleId));

        await Assert.ThrowsAsync<ArgumentException>(() => sync.JoinAsync(ICloudAccountMode, null, null, local, Ct));
        foreach (var id in new[] { "../" + plausibleId, @"..\" + plausibleId, plausibleId })
        {
            var error = await Assert.ThrowsAsync<IOException>(() => sync.JoinAsync(ICloudAccountMode, id, null, local, Ct));
            Assert.Contains("unavailable", error.Message);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => sync.JoinAsync(ICloudAccountMode, "C:" + plausibleId, null, local, Ct));
        location = location with { Path = "relative path" };
        await Assert.ThrowsAsync<IOException>(() => sync.ListCloudProjectsAsync(ICloudAccountMode, null, Ct));
        location = new(cloud, "");
        await Assert.ThrowsAsync<IOException>(() => sync.ListCloudProjectsAsync(ICloudAccountMode, null, Ct));
        location = new(cloud, "account");
        permitted = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sync.JoinAsync(ICloudAccountMode, plausibleId, null, local, Ct));
        Assert.False(Directory.Exists(local));
        Assert.Null(workspace.Projects.ProjectRoot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ICloudRetriesIncompleteSetupUsingTheSameFolderAndAnyPublishedRevision(bool revisionWasPublished)
    {
        using var temporary = new TempDir();
        var cloud = temporary.Combine("iCloud Drive", "Novalist");
        Directory.CreateDirectory(cloud);
        var settings = temporary.Combine("Settings");
        using var workspace = new Workspace(settings);
        await CreateNovelAsync(workspace, temporary.Path);
        var resolutions = 0;
        Task<ProjectSyncWorkspace.AppleDriveFolder> Resolve(CancellationToken _)
        {
            if (++resolutions == 2 && !revisionWasPublished)
                throw new IOException("The provider stopped during initial setup.");
            return Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(cloud, "account"));
        }

        await using (var sync = new ProjectSyncWorkspace(workspace, new MemoryCredentials(), appleFolder: Resolve))
        {
            if (revisionWasPublished)
                Assert.Equal("uploaded", (await sync.EnableAsync(ICloudAccountMode, null, null, Ct)).State);
            else
                await Assert.ThrowsAsync<IOException>(() => sync.EnableAsync(ICloudAccountMode, null, null, Ct));
        }

        var linkedFolder = Assert.Single(Directory.GetDirectories(cloud));
        var store = new FolderUserSyncStore(linkedFolder);
        var before = await store.ListAsync(Ct);
        var config = Assert.Single(Directory.GetFiles(Path.Combine(settings, "ProjectSync"), "*.json"));
        var saved = await ReadICloudLinkAsync(config);
        if (revisionWasPublished)
        {
            Assert.Single(before);
            // Simulate an interrupted final settings write, after a complete
            // cloud publication became visible and the initial ID was saved.
            await WriteICloudLinkAsync(config, saved with { PendingSetup = true });
        }
        else
        {
            Assert.Empty(before);
            Assert.True(saved.PendingSetup);
        }

        await using var restarted = new ProjectSyncWorkspace(workspace, new MemoryCredentials(), appleFolder: Resolve);
        var pending = await restarted.GetStatusAsync(Ct);
        Assert.Equal("setup-pending", pending.State);
        Assert.Equal(ICloudAccountMode, pending.Mode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.SyncAsync(Ct));
        Assert.Equal("uploaded", (await restarted.EnableAsync(ICloudAccountMode, null, null, Ct)).State);
        Assert.Equal(linkedFolder, Assert.Single(Directory.GetDirectories(cloud)));
        var head = Assert.Single(await store.ListAsync(Ct));
        if (revisionWasPublished) Assert.Equal(Assert.Single(before).Id, head.Id);
        var completed = await ReadICloudLinkAsync(config);
        Assert.False(completed.PendingSetup);
        Assert.Equal(saved.Id, completed.Id);
        Assert.Equal(head.Id, completed.Baseline);
    }

    [Fact]
    public async Task ICloudSetupRetryCannotReuseTheInitialRevisionIdForChangedContent()
    {
        using var temporary = new TempDir();
        var cloud = Directory.CreateDirectory(temporary.Combine("iCloud Drive", "Novalist")).FullName;
        var settings = temporary.Combine("Settings");
        using var workspace = new Workspace(settings);
        var (chapter, scene) = await CreateNovelAsync(workspace, temporary.Path);
        var commits = 0;
        var provider = new ProjectSyncWorkspace.AppleFileOperations(
            (_, _, _) => Task.FromResult(Array.Empty<string>()),
            (_, _, _, _) => Task.FromResult(true),
            (_, folder, revision, stagedPath, _) =>
            {
                if (++commits == 1) throw new IOException("The initial publication was interrupted.");
                File.Copy(stagedPath, Path.Combine(cloud, folder, revision));
                return Task.CompletedTask;
            });
        await using var sync = new ProjectSyncWorkspace(workspace, new MemoryCredentials(),
            appleFolder: _ => Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(cloud, "account")),
            appleFiles: provider);

        await Assert.ThrowsAsync<IOException>(() => sync.EnableAsync(ICloudAccountMode, null, null, Ct));
        var linkPath = Assert.Single(Directory.GetFiles(Path.Combine(settings, "ProjectSync"), "*.json"));
        var pending = await ReadICloudLinkAsync(linkPath);
        Assert.True(pending.PendingSetup);
        Assert.NotNull(pending.Baseline);
        Assert.NotNull(pending.PendingContentHash);

        await workspace.Projects.WriteSceneContentAsync(chapter, scene, "<p>Different text</p>");
        var changed = await Assert.ThrowsAsync<IOException>(() => sync.EnableAsync(ICloudAccountMode, null, null, Ct));
        Assert.Contains("working copy changed", changed.Message);
        Assert.Equal(1, commits);
        Assert.Equal(pending, await ReadICloudLinkAsync(linkPath));

        await workspace.Projects.WriteSceneContentAsync(chapter, scene, "<p>Initial text</p>");
        Assert.Equal("uploaded", (await sync.EnableAsync(ICloudAccountMode, null, null, Ct)).State);
        var completed = await ReadICloudLinkAsync(linkPath);
        Assert.Equal(pending.Baseline, completed.Baseline);
        Assert.False(completed.PendingSetup);
        Assert.Null(completed.PendingContentHash);
        var store = new FolderUserSyncStore(Path.Combine(cloud, completed.Folder!));
        Assert.Equal(pending.Baseline, Assert.Single(await store.ListAsync(Ct)).Id);
    }

    [Fact]
    public async Task ICloudSetupRetryKeepsItsOriginalBaselineWhenASecondDeviceAdvancesTheHistory()
    {
        using var temporary = new TempDir();
        var cloud = temporary.Combine("iCloud Drive", "Novalist");
        Directory.CreateDirectory(cloud);
        var settings = temporary.Combine("Owner settings");
        using var owner = new Workspace(settings);
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        Task<ProjectSyncWorkspace.AppleDriveFolder> Resolve(CancellationToken _) =>
            Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(cloud, "account"));
        await using var ownerSync = new ProjectSyncWorkspace(owner, new MemoryCredentials(), appleFolder: Resolve);
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials(), appleFolder: Resolve);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await ownerSync.EnableAsync(ICloudAccountMode, null, null, Ct);
        var choice = Assert.Single(await guestSync.ListCloudProjectsAsync(ICloudAccountMode, null, Ct));
        var linkPath = Assert.Single(Directory.GetFiles(Path.Combine(settings, "ProjectSync"), "*.json"));
        var initial = await ReadICloudLinkAsync(linkPath);
        await WriteICloudLinkAsync(linkPath, initial with { PendingSetup = true });

        await guestSync.JoinAsync(ICloudAccountMode, choice.Id, null, temporary.Combine("Guest working copy"), Ct);
        await guest.Projects.WriteSceneContentAsync(chapter, scene, "<p>Newer edit from the second device</p>");
        Assert.Equal("uploaded", (await guestSync.SyncAsync(Ct)).Status.State);
        Assert.Equal("setup-pending", (await ownerSync.GetStatusAsync(Ct)).State);
        Assert.Equal("uploaded", (await ownerSync.EnableAsync(ICloudAccountMode, null, null, Ct)).State);
        Assert.Equal(initial.Baseline, (await ReadICloudLinkAsync(linkPath)).Baseline);
        Assert.Equal("<p>Initial text</p>", await ReadAsync(owner, chapter, scene));
        Assert.Equal("downloaded", (await ownerSync.SyncAsync(Ct)).Status.State);
        Assert.Equal("<p>Newer edit from the second device</p>", await ReadAsync(owner, chapter, scene));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(cloud, choice.Id), "*.nvsync").Length);
    }

    [Fact]
    public async Task ICloudPendingSetupCanBeCancelledAfterAnAccountChangeWithoutDeletingCloudRevisions()
    {
        using var temporary = new TempDir();
        var cloud = temporary.Combine("iCloud Drive", "Novalist");
        Directory.CreateDirectory(cloud);
        var settings = temporary.Combine("Settings");
        using var workspace = new Workspace(settings);
        var account = "account A";
        await using var sync = new ProjectSyncWorkspace(workspace, new MemoryCredentials(),
            appleFolder: _ => Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(cloud, account)));
        await CreateNovelAsync(workspace, temporary.Path);
        await sync.EnableAsync(ICloudAccountMode, null, null, Ct);
        var linkPath = Assert.Single(Directory.GetFiles(Path.Combine(settings, "ProjectSync"), "*.json"));
        var link = await ReadICloudLinkAsync(linkPath);
        await WriteICloudLinkAsync(linkPath, link with { PendingSetup = true });

        account = "account B";
        Assert.Equal("setup-pending", (await sync.GetStatusAsync(Ct)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.EnableAsync(ICloudAccountMode, null, null, Ct));
        Assert.Equal("disabled", (await sync.DisableAsync(Ct)).State);
        Assert.False(File.Exists(linkPath));
        Assert.Single(Directory.GetFiles(Path.Combine(cloud, link.Folder!), "*.nvsync"));
        Assert.Equal("uploaded", (await sync.EnableAsync(ICloudAccountMode, null, null, Ct)).State);
        Assert.Equal(2, Directory.GetDirectories(cloud).Length);
    }

    [Fact]
    public async Task ICloudDoesNotUseMissingOrCorruptPreviouslySavedStorageLinks()
    {
        using var temporary = new TempDir();
        var cloud = temporary.Combine("iCloud Drive", "Novalist");
        Directory.CreateDirectory(cloud);
        var settings = temporary.Combine("Settings");
        using var workspace = new Workspace(settings);
        await using var sync = new ProjectSyncWorkspace(workspace, new MemoryCredentials(),
            appleFolder: _ => Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(cloud, "account")));
        await CreateNovelAsync(workspace, temporary.Path);
        await sync.EnableAsync(ICloudAccountMode, null, null, Ct);
        var linkPath = Assert.Single(Directory.GetFiles(Path.Combine(settings, "ProjectSync"), "*.json"));
        var link = await ReadICloudLinkAsync(linkPath);
        var invalidLinks = new[] { link with { Folder = null }, link with { AccountId = null }, link with { Folder = "../" + link.Folder } };
        foreach (var invalid in invalidLinks)
        {
            await WriteICloudLinkAsync(linkPath, invalid);
            await Assert.ThrowsAsync<InvalidDataException>(() => sync.SyncAsync(Ct));
        }

        await WriteICloudLinkAsync(linkPath, link);
        Directory.Move(Path.Combine(cloud, link.Folder!), temporary.Combine("Provider removed project"));
        var missing = await Assert.ThrowsAsync<IOException>(() => sync.SyncAsync(Ct));
        Assert.Contains("unavailable in iCloud Drive", missing.Message);
        Assert.Empty(Directory.GetDirectories(cloud));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ICloudSetupRetryDoesNotReplaceCloudRevisionsItCannotLink(bool divergent)
    {
        using var temporary = new TempDir();
        var cloud = temporary.Combine("iCloud Drive", "Novalist");
        Directory.CreateDirectory(cloud);
        var settings = temporary.Combine("Settings");
        using var workspace = new Workspace(settings);
        await using var sync = new ProjectSyncWorkspace(workspace, new MemoryCredentials(),
            appleFolder: _ => Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(cloud, "account")));
        var (chapter, scene) = await CreateNovelAsync(workspace, temporary.Path);
        await sync.EnableAsync(ICloudAccountMode, null, null, Ct);
        var linkPath = Assert.Single(Directory.GetFiles(Path.Combine(settings, "ProjectSync"), "*.json"));
        var link = await ReadICloudLinkAsync(linkPath);
        await WriteICloudLinkAsync(linkPath, link with { PendingSetup = true, Baseline = null });

        await workspace.Projects.WriteSceneContentAsync(chapter, scene, "<p>Another revision</p>");
        var store = new FolderUserSyncStore(Path.Combine(cloud, link.Folder!));
        if (divergent)
        {
            var project = workspace.Projects.ProjectRoot!;
            using var archive = new MemoryStream();
            await ProjectCheckpoint.CreateAsync(project, archive, () => ProjectContentSelection.Read(project), Ct);
            var alternate = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
            archive.Position = 0;
            await store.PublishAsync(alternate, archive, Ct);
        }

        var conflict = await Assert.ThrowsAsync<IOException>(() => sync.EnableAsync(ICloudAccountMode, null, null, Ct));
        Assert.Contains(divergent ? "different versions" : "different initial revision", conflict.Message);
        Assert.Equal(divergent ? 2 : 1, UserSyncHistory.Heads(await store.ListAsync(Ct)).Count);
        Assert.Equal("<p>Another revision</p>", await ReadAsync(workspace, chapter, scene));
        Assert.True((await ReadICloudLinkAsync(linkPath)).PendingSetup);
    }

    [Fact(SkipWhen = nameof(IsWindows), Skip = "Windows symlink creation requires developer mode or administrator rights.")]
    public async Task ICloudCannotFollowAProjectFolderLinkOutsideTheUsersContainer()
    {
        using var temporary = new TempDir();
        var cloud = temporary.Combine("iCloud Drive", "Novalist");
        Directory.CreateDirectory(cloud);
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        Task<ProjectSyncWorkspace.AppleDriveFolder> Resolve(CancellationToken _) =>
            Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(cloud, "account"));
        await using var ownerSync = new ProjectSyncWorkspace(owner, new MemoryCredentials(), appleFolder: Resolve);
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials(), appleFolder: Resolve);
        await CreateNovelAsync(owner, temporary.Path);
        await ownerSync.EnableAsync(ICloudAccountMode, null, null, Ct);
        var choice = Assert.Single(await ownerSync.ListCloudProjectsAsync(ICloudAccountMode, null, Ct));
        var projectPath = Path.Combine(cloud, choice.Id);
        var outside = temporary.Combine("Outside iCloud Drive");
        Directory.Move(projectPath, outside);
        try
        {
            Directory.CreateSymbolicLink(projectPath, outside);
            var destination = temporary.Combine("Guest working copy");
            await Assert.ThrowsAsync<InvalidDataException>(() => guestSync.JoinAsync(ICloudAccountMode, choice.Id, null, destination, Ct));
            Assert.False(Directory.Exists(destination));
            await Assert.ThrowsAsync<InvalidDataException>(() => ownerSync.SyncAsync(Ct));
            Assert.Single(Directory.GetFiles(outside, "*.nvsync"));
        }
        finally
        {
            if (Directory.Exists(projectPath)) Directory.Delete(projectPath);
        }
    }

    [Fact]
    public async Task ICloudDoesNotCreateSyncDataInsideTheLocalWorkingCopy()
    {
        using var temporary = new TempDir();
        using var workspace = new Workspace(temporary.Combine("Settings"));
        await CreateNovelAsync(workspace, temporary.Path);
        var overlapping = Path.Combine(workspace.Projects.ProjectRoot!, "Inside the local working copy");
        Directory.CreateDirectory(overlapping);
        await using var sync = new ProjectSyncWorkspace(workspace, new MemoryCredentials(),
            appleFolder: _ => Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(overlapping, "account")));

        await Assert.ThrowsAsync<IOException>(() => sync.EnableAsync(ICloudAccountMode, null, null, Ct));
        Assert.Empty(Directory.EnumerateFileSystemEntries(overlapping));
        Assert.Equal("disabled", (await sync.GetStatusAsync(Ct)).State);
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    private static async Task<ProjectSyncWorkspace.Link> ReadICloudLinkAsync(string file) =>
        JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(await File.ReadAllTextAsync(file, Ct))!;

    private static Task WriteICloudLinkAsync(string file, ProjectSyncWorkspace.Link link) =>
        File.WriteAllTextAsync(file, JsonSerializer.Serialize(link), Ct);
}
