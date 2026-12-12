using System.Text.Json;
using Nerdbank.Streams;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Sync.Client.UserSync;
using StreamJsonRpc;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed partial class ProjectSyncWorkspaceTests
{
    private const string GoogleDriveMode = "google-drive-account";

    [Theory]
    [InlineData("list")]
    [InlineData("upload")]
    [InlineData("download")]
    public async Task GoogleDriveNetworkWaitsLeaveSceneWritesOnTheNormalDispatchPath(string phase)
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        using var drive = new DriveWorkspaceTransport();
        using var paused = new PausingDriveTransport(drive);
        using var http = new HttpClient(paused);
        var ownerCredentials = new MemoryCredentials();
        var guestCredentials = new MemoryCredentials();
        await using var ownerSync = await CreateDriveSyncAsync(owner, ownerCredentials, http);
        await using var guestSync = await CreateDriveSyncAsync(guest, guestCredentials, http);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await ownerSync.EnableAsync(GoogleDriveMode, null, null, Ct, "account-one");
        const string earlier = "<p>Published before the writer kept going</p>";
        const string later = "<p>Written while Google Drive was waiting</p>";
        if (phase == "upload") await owner.Projects.WriteSceneContentAsync(chapter, scene, earlier);
        if (phase == "download")
        {
            var cloud = Assert.Single(await guestSync.ListCloudProjectsAsync(GoogleDriveMode, "account-one", Ct));
            await guestSync.JoinAsync(GoogleDriveMode, cloud.Id, null, temporary.Combine("Guest copy"), Ct, "account-one");
            await guest.Projects.WriteSceneContentAsync(chapter, scene, earlier);
            Assert.Equal("uploaded", (await guestSync.SyncAsync(Ct)).Status.State);
        }
        var mediaRequests = 0;
        paused.Match = phase switch
        {
            "list" => IsDriveListing,
            "upload" => request => request.Method == HttpMethod.Put,
            // Listing reads a header from each revision. The next read stages
            // the chosen archive before the workspace begins applying it.
            _ => request => request.RequestUri!.Query.Contains("alt=media", StringComparison.Ordinal) &&
                Interlocked.Increment(ref mediaRequests) == drive.RevisionCount + 1
        };

        using var gate = new SemaphoreSlim(1, 1);
        var (client, server) = DriveSyncDispatchPair(owner, ownerSync, gate);
        using var clientLifetime = client;
        using var serverLifetime = server;
        var syncing = client.InvokeAsync<ProjectSyncWorkspace.SyncResult>("projectSync/run");
        try
        {
            await paused.Entered.Task.WaitAsync(TestWait.Deadline, Ct);
            var write = await client.InvokeAsync<SceneWriteResultDto>("scenes/write", chapter.Guid, scene.Id, later, "Local draft")
                .WaitAsync(TestWait.Deadline, Ct);
            Assert.False(write.Conflicted);
            Assert.Equal(later, await ReadAsync(owner, chapter, scene));
            Assert.False(syncing.IsCompleted);
            var overlapping = await Assert.ThrowsAsync<RemoteInvocationException>(
                () => client.InvokeAsync<ProjectSyncWorkspace.SyncResult>("projectSync/run").WaitAsync(TestWait.Deadline, Ct));
            Assert.Contains("already syncing this project", overlapping.Message);
        }
        finally { paused.Resume(); }

        if (phase == "download")
        {
            var stale = await Assert.ThrowsAsync<RemoteInvocationException>(() => syncing.WaitAsync(TestWait.Deadline, Ct));
            Assert.Contains("project changed during sync", stale.Message);
            Assert.Equal(later, await ReadAsync(owner, chapter, scene));
            Assert.Equal(2, drive.RevisionCount);
            Assert.Equal("conflict", (await client.InvokeAsync<ProjectSyncWorkspace.SyncResult>("projectSync/run")).Status.State);
        }
        else
        {
            Assert.Equal("uploaded", (await syncing.WaitAsync(TestWait.Deadline, Ct)).Status.State);
            Assert.Equal(later, await ReadAsync(owner, chapter, scene));
            var next = await client.InvokeAsync<ProjectSyncWorkspace.SyncResult>("projectSync/run");
            Assert.Equal(phase == "upload" ? "uploaded" : "current", next.Status.State);
            Assert.Equal(phase == "upload" ? 3 : 2, drive.RevisionCount);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DriveDownloadCannotReplaceTheWorkingCopyAfterAnAccountChange(bool switchAccount)
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        using var drive = new DriveWorkspaceTransport();
        using var paused = new PausingDriveTransport(drive);
        using var http = new HttpClient(paused);
        var credentials = new MemoryCredentials();
        await using var ownerSync = await CreateDriveSyncAsync(owner, credentials, http);
        await using var guestSync = await CreateDriveSyncAsync(guest, new MemoryCredentials(), http);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        var original = await ReadAsync(owner, chapter, scene);
        await ownerSync.EnableAsync(GoogleDriveMode, null, null, Ct, "account-one");
        var cloud = Assert.Single(await guestSync.ListCloudProjectsAsync(GoogleDriveMode, "account-one", Ct));
        await guestSync.JoinAsync(GoogleDriveMode, cloud.Id, null, temporary.Combine("Guest copy"), Ct, "account-one");
        const string remote = "<p>Updated on the other device</p>";
        await guest.Projects.WriteSceneContentAsync(chapter, scene, remote);
        Assert.Equal("uploaded", (await guestSync.SyncAsync(Ct)).Status.State);

        // Stop the last media request after authorization, beyond the header reads.
        var mediaRequests = 0;
        paused.Match = request => request.RequestUri!.Query.Contains("alt=media", StringComparison.Ordinal) &&
            Interlocked.Increment(ref mediaRequests) == drive.RevisionCount + 1;
        using var gate = new SemaphoreSlim(1, 1);
        var (client, server) = DriveSyncDispatchPair(owner, ownerSync, gate);
        using var clientLifetime = client;
        using var serverLifetime = server;
        var syncing = client.InvokeAsync<ProjectSyncWorkspace.SyncResult>("projectSync/run");
        try
        {
            await paused.Entered.Task.WaitAsync(TestWait.Deadline, Ct);
            await client.InvokeAsync("projectSync/disconnectGoogle").WaitAsync(TestWait.Deadline, Ct);
            if (switchAccount) await PopulateGoogleAsync(credentials, "account-two");
        }
        finally { paused.Resume(); }

        var stale = await Assert.ThrowsAsync<RemoteInvocationException>(() => syncing.WaitAsync(TestWait.Deadline, Ct));
        Assert.Contains("account", stale.Message);
        Assert.Equal(original, await ReadAsync(owner, chapter, scene));
        Assert.Equal(remote, await ReadAsync(guest, chapter, scene));
        await PopulateGoogleAsync(credentials, "account-one");
        var resumed = await client.InvokeAsync<ProjectSyncWorkspace.SyncResult>("projectSync/run").WaitAsync(TestWait.Deadline, Ct);
        Assert.Equal("downloaded", resumed.Status.State);
        Assert.Equal(remote, await ReadAsync(owner, chapter, scene));
        Assert.Equal(2, drive.RevisionCount);
    }

    [Theory]
    [InlineData("join")]
    [InlineData("resume")]
    [InlineData("resolve")]
    [InlineData("reconcile")]
    public async Task DriveAccountSwitchDuringTheFinalDownloadCannotInstallOrOpenAnotherAccountsCopy(string route)
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        using var drive = new DriveWorkspaceTransport();
        using var paused = new PausingDriveTransport(drive);
        using var http = new HttpClient(paused);
        var credentials = new MemoryCredentials();
        await using var ownerSync = await CreateDriveSyncAsync(owner, new MemoryCredentials(), http);
        await using var guestSync = await CreateDriveSyncAsync(guest, credentials, http);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await ownerSync.EnableAsync(GoogleDriveMode, null, null, Ct, "account-one");
        var cloud = Assert.Single(await guestSync.ListCloudProjectsAsync(GoogleDriveMode, "account-one", Ct));
        var destination = temporary.Combine("Guest copy");
        const string local = "<p>My unpublished edit</p>";
        const string remote = "<p>Other device</p>";
        using var gate = new SemaphoreSlim(1, 1);
        var (client, server) = DriveSyncDispatchPair(guest, guestSync, gate);
        using var clientLifetime = client;
        using var serverLifetime = server;

        Task<ProjectSyncWorkspace.SyncResult> Join() => client.InvokeAsync<ProjectSyncWorkspace.SyncResult>(
            "projectSync/join", GoogleDriveMode, cloud.Id, null, destination, "account-one");
        Func<Task<ProjectSyncWorkspace.SyncResult>> apply = Join;
        if (route is "join" or "resume")
        {
            if (route == "resume")
            {
                // The previous join installed its files but did not finish opening.
                await Join();
                await guest.CloseProjectAsync();
                var path = Assert.Single(Directory.GetFiles(Path.Combine(guest.SettingsDirectory!, "ProjectSync"), "*.json"));
                var link = JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(await File.ReadAllTextAsync(path, Ct))!;
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(link with { PendingJoin = true }), Ct);
            }
            // A resumed join has already cached the header. Pause the archive download in both cases.
            var archiveRequest = route == "resume" ? 1 : drive.RevisionCount + 1;
            var mediaRequests = 0;
            paused.Match = request => request.RequestUri!.Query.Contains("alt=media", StringComparison.Ordinal) &&
                Interlocked.Increment(ref mediaRequests) == archiveRequest;
        }
        else
        {
            await Join();
            await guest.WriteSceneAsync(chapter.Guid, scene.Id, local, "My unpublished edit");
            await owner.WriteSceneAsync(chapter.Guid, scene.Id, remote, "Other device");
            Assert.Equal("uploaded", (await ownerSync.SyncAsync(Ct)).Status.State);
            var heads = (await guestSync.SyncAsync(Ct)).Status.Versions!;
            var review = await guestSync.ReviewAsync(heads, Ct);
            Assert.Equal("both", Assert.Single(review.Scenes).Change);
            apply = route == "resolve"
                ? () => client.InvokeAsync<ProjectSyncWorkspace.SyncResult>("projectSync/resolve", heads.Single(), heads, review.WholeCopyToken)
                : () => client.InvokeAsync<ProjectSyncWorkspace.SyncResult>("projectSync/reconcile", heads, review.Token,
                    new[] { new ProjectSyncWorkspace.SceneChoice(scene.Id, "remote") });
            // Both decisions publish a new revision, then fetch it for installation.
            drive.AfterRevisionSaved = () =>
                paused.Match = request => request.RequestUri!.Query.Contains("alt=media", StringComparison.Ordinal);
        }

        var applying = apply();
        try
        {
            await paused.Entered.Task.WaitAsync(TestWait.Deadline, Ct);
            await client.InvokeAsync("projectSync/disconnectGoogle").WaitAsync(TestWait.Deadline, Ct);
            await PopulateGoogleAsync(credentials, "account-two");
        }
        finally { paused.Resume(); }
        var stale = await Assert.ThrowsAsync<RemoteInvocationException>(() => applying.WaitAsync(TestWait.Deadline, Ct));
        Assert.Contains("account", stale.Message);
        await PopulateGoogleAsync(credentials, "account-one");
        if (route is "join" or "resume")
        {
            Assert.Null(guest.Projects.ProjectRoot);
            Assert.Equal(route == "resume", Directory.Exists(destination));
            Assert.Equal("downloaded", (await Join()).Status.State);
            Assert.Equal("<p>Initial text</p>", await ReadAsync(guest, chapter, scene));
        }
        else
        {
            Assert.Equal(local, await ReadAsync(guest, chapter, scene));
            Assert.Equal(remote, await ReadAsync(owner, chapter, scene));
            Assert.Equal(3, drive.RevisionCount);
            Assert.Equal("conflict", (await guestSync.SyncAsync(Ct)).Status.State);
        }
    }

    [Theory]
    [InlineData("epoch")]
    [InlineData("link")]
    [InlineData("resolve")]
    public async Task DriveIgnoresAResponseAfterTheWorkspaceOrSyncSetupChanges(string change)
    {
        using var temporary = new TempDir();
        using var workspace = new Workspace(temporary.Combine("Settings"));
        using var drive = new DriveWorkspaceTransport();
        using var paused = new PausingDriveTransport(drive);
        using var http = new HttpClient(paused);
        await using var sync = await CreateDriveSyncAsync(workspace, new MemoryCredentials(), http);
        var (chapter, scene) = await CreateNovelAsync(workspace, temporary.Path);
        await sync.EnableAsync(GoogleDriveMode, null, null, Ct, "account-one");
        await workspace.Projects.WriteSceneContentAsync(chapter, scene, "<p>Still a local edit</p>");
        var root = workspace.Projects.ProjectRoot!;
        paused.Match = IsDriveListing;

        using var gate = new SemaphoreSlim(1, 1);
        var (client, server) = DriveSyncDispatchPair(workspace, sync, gate);
        using var clientLifetime = client;
        using var serverLifetime = server;
        var syncing = client.InvokeAsync<ProjectSyncWorkspace.SyncResult>("projectSync/run");
        try
        {
            await paused.Entered.Task.WaitAsync(TestWait.Deadline, Ct);
            if (change == "epoch")
            {
                var opened = await client.InvokeAsync<ProjectStateDto>("project/open", root).WaitAsync(TestWait.Deadline, Ct);
                Assert.Equal(root, opened.ProjectPath);
                Assert.Equal(1, workspace.Coordinator!.Epoch);
            }
            else if (change == "link")
            {
                var disabled = await client.InvokeAsync<ProjectSyncWorkspace.Status>("projectSync/disable").WaitAsync(TestWait.Deadline, Ct);
                Assert.Equal("disabled", disabled.State);
            }
            else
            {
                // Resolve is itself a workspace transaction, so its attempted
                // transition invalidates the epoch without publishing a copy.
                var resolve = await Assert.ThrowsAsync<RemoteInvocationException>(() => client
                    .InvokeAsync<ProjectSyncWorkspace.SyncResult>("projectSync/resolve", null, Array.Empty<Guid>(), "stale")
                    .WaitAsync(TestWait.Deadline, Ct));
                Assert.Contains("already syncing this project", resolve.Message);
            }
        }
        finally { paused.Resume(); }
        var stale = await Assert.ThrowsAsync<RemoteInvocationException>(() => syncing.WaitAsync(TestWait.Deadline, Ct));
        Assert.Contains("project or sync setup changed", stale.Message);
        Assert.Equal("<p>Still a local edit</p>", await ReadAsync(workspace, chapter, scene));
        Assert.Equal(1, drive.RevisionCount);
        if (change == "link")
        {
            var disabled = await client.InvokeAsync<ProjectSyncWorkspace.Status>("projectSync/status");
            Assert.Equal("disabled", disabled.State);
            var repeated = await Assert.ThrowsAsync<RemoteInvocationException>(
                () => client.InvokeAsync<ProjectSyncWorkspace.Status>("projectSync/disable").WaitAsync(TestWait.Deadline, Ct));
            Assert.Contains("no project sync setup", repeated.Message);
        }
    }

    private static async Task<ProjectSyncWorkspace> CreateDriveSyncAsync(Workspace workspace, MemoryCredentials secrets, HttpClient transport)
    {
        await PopulateGoogleAsync(secrets, "account-one");
        return new ProjectSyncWorkspace(workspace, secrets,
            googleAccount: new GoogleDriveAccount(secrets, CancelBrowser, "test-client", transport: transport));
    }

    private static (JsonRpc Client, JsonRpc Server) DriveSyncDispatchPair(
        Workspace workspace, ProjectSyncWorkspace sync, SemaphoreSlim gate)
    {
        var coordinator = new WorkspaceCoordinator(workspace, gate);
        workspace.Coordinator = coordinator;
        coordinator.Validate(new("1", 0, null), "project/getState");
        coordinator.Notify = (method, payload) =>
        {
            var token = JsonSerializer.SerializeToElement(payload).GetProperty("token").GetString()!;
            if (method == "workspace/prepare") coordinator.Prepared(token, true, null);
            if (method == "workspace/changed") coordinator.Applied(token);
            return Task.CompletedTask;
        };
        var (serverStream, clientStream) = FullDuplexStream.CreatePair();
        static HeaderDelimitedMessageHandler Handler(Stream stream)
        {
            var formatter = new SystemTextJsonFormatter();
            formatter.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            return new(stream, stream, formatter);
        }
        var server = new SerialDispatchJsonRpc(Handler(serverStream), gate, coordinator: coordinator);
        server.AddLocalRpcTarget(new ProjectSyncRpc(sync));
        server.AddLocalRpcTarget(new ProjectRpc(workspace));
        server.AddLocalRpcTarget(new ScenesRpc(workspace));
        server.StartListening();
        var client = new JsonRpc(Handler(clientStream));
        client.StartListening();
        return (client, server);
    }

    private static bool IsDriveListing(HttpRequestMessage request) =>
        request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/drive/v3/files";

    private sealed class PausingDriveTransport(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<HttpRequestMessage, bool>? Match { get; set; }

        internal void Resume() => resume.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Match?.Invoke(request) == true && Entered.TrySetResult()) await resume.Task.WaitAsync(ct);
            return await base.SendAsync(request, ct);
        }
    }
}
