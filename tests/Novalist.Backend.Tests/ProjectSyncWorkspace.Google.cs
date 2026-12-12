using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Sync.Client.UserSync;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed partial class ProjectSyncWorkspaceTests
{
    [Fact]
    public async Task GoogleAccountCreatesRemoteFolderAndReopensTheProjectOnAnotherProfile()
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        using var handler = new DriveWorkspaceTransport();
        using var http = new HttpClient(handler);
        var ownerCredentials = new MemoryCredentials();
        var guestCredentials = new MemoryCredentials();
        await PopulateGoogleAsync(ownerCredentials, "account-one");
        await PopulateGoogleAsync(guestCredentials, "account-one");
        var ownerGoogle = new GoogleDriveAccount(ownerCredentials, CancelBrowser, "test-client", transport: http);
        var guestGoogle = new GoogleDriveAccount(guestCredentials, CancelBrowser, "test-client", transport: http);
        await using var ownerSession = new ProjectSyncWorkspace(owner, ownerCredentials, googleAccount: ownerGoogle);
        await using var guestSession = new ProjectSyncWorkspace(guest, guestCredentials, googleAccount: guestGoogle);
        var publisher = new ProjectSyncRpc(ownerSession);
        var receiver = new ProjectSyncRpc(guestSession);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        const string mode = "google-drive-account";

        var providers = await publisher.CloudProvidersAsync(Ct);
        Assert.True(providers.GoogleAvailable);
        Assert.False(providers.AppleAvailable);
        Assert.Equal("owner@example.test", providers.GoogleAccount?.Email);
        Assert.Empty(await publisher.CloudProjectsAsync(mode, "account-one", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.ConnectGoogleAsync(Ct));
        Assert.Equal("uploaded", (await publisher.EnableAsync(mode, null, null, "account-one", Ct)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.EnableAsync(mode, null, null, "account-one", Ct));
        var created = Assert.Single(await receiver.CloudProjectsAsync(mode, "account-one", Ct));
        Assert.Equal("novel", created.Name, ignoreCase: true);
        await Assert.ThrowsAsync<IOException>(() =>
            receiver.JoinAsync(mode, "wrong-folder", null, temporary.Combine("Other copy"), "account-one", Ct));
        var opened = await receiver.JoinAsync(mode, created.Id, null, temporary.Combine("Google copy"), "account-one", Ct);
        Assert.Equal("downloaded", opened.Status.State);
        Assert.Equal("<p>Initial text</p>", await ReadAsync(guest, chapter, scene));

        await owner.Projects.WriteSceneContentAsync(chapter, scene, "<p>Second revision from Drive</p>");
        Assert.Equal("uploaded", (await publisher.RunAsync(Ct)).Status.State);
        Assert.Equal("downloaded", (await receiver.RunAsync(Ct)).Status.State);
        Assert.Equal("<p>Second revision from Drive</p>", await ReadAsync(guest, chapter, scene));

        await receiver.DisconnectGoogleAsync(Ct);
        Assert.Null((await receiver.CloudProvidersAsync(Ct)).GoogleAccount);
        await Assert.ThrowsAsync<InvalidOperationException>(() => receiver.CloudProjectsAsync(mode, "account-one", Ct));
        await PopulateGoogleAsync(guestCredentials, "account-two");
        await Assert.ThrowsAsync<InvalidOperationException>(() => receiver.RunAsync(Ct));
        Assert.Equal(2, handler.RevisionCount);
        Assert.Equal("disabled", (await receiver.DisableAsync(Ct)).State);
    }

    [Fact]
    public async Task DriveSyncRelistsEveryRunButOnlyDownloadsNewOrChangedHeaders()
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Settings"));
        using var drive = new DriveWorkspaceTransport();
        using var http = new HttpClient(drive);
        await using var sync = await CreateDriveSyncAsync(owner, new MemoryCredentials(), http);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await sync.EnableAsync(GoogleDriveMode, null, null, Ct, "account-one");
        await owner.Projects.WriteSceneContentAsync(chapter, scene, "<p>Second revision</p>");
        Assert.Equal("uploaded", (await sync.SyncAsync(Ct)).Status.State);
        Assert.Equal(2, drive.RevisionCount);
        Assert.Equal("current", (await sync.SyncAsync(Ct)).Status.State);
        var listings = drive.RevisionListings;
        var reads = drive.MediaReads;

        Assert.Equal("current", (await sync.SyncAsync(Ct)).Status.State);
        Assert.Equal(listings + 1, drive.RevisionListings);
        Assert.Equal(reads, drive.MediaReads);

        // A replacement can preserve the revision's filename, size and modification time.
        drive.ChangeRevision(replace: true);
        Assert.Equal("current", (await sync.SyncAsync(Ct)).Status.State);
        Assert.Equal(reads + 1, drive.MediaReads);
        drive.ChangeRevision(replace: false);
        Assert.Equal("current", (await sync.SyncAsync(Ct)).Status.State);
        Assert.Equal(reads + 2, drive.MediaReads);
    }

    [Fact]
    public async Task GoogleSetupRequiresTheDisplayedAccountAndResumesTheOriginalFolder()
    {
        using var temporary = new TempDir();
        using var workspace = new Workspace(temporary.Combine("Settings"));
        using var handler = new DriveWorkspaceTransport { LoseFolderCreateResponse = true };
        using var http = new HttpClient(handler);
        var credentials = new MemoryCredentials();
        await PopulateGoogleAsync(credentials, "account-two");
        var google = new GoogleDriveAccount(credentials, CancelBrowser, "test-client", transport: http);
        await using var sync = new ProjectSyncWorkspace(workspace, credentials, googleAccount: google);
        var rpc = new ProjectSyncRpc(sync);
        await CreateNovelAsync(workspace, temporary.Path);
        const string mode = "google-drive-account";

        await Assert.ThrowsAsync<InvalidOperationException>(() => rpc.EnableAsync(mode, null, null, "account-one", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rpc.CloudProjectsAsync(mode, "account-one", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rpc.JoinAsync(mode, "old-folder", null, temporary.Combine("New project"), "account-one", Ct));
        Assert.Equal(0, handler.FolderCount);

        await Assert.ThrowsAnyAsync<IOException>(() => rpc.EnableAsync(mode, null, null, "account-two", Ct));
        Assert.Equal("setup-pending", (await rpc.StatusAsync(Ct)).State);
        Assert.Equal(1, handler.FolderCount);
        Assert.Equal(0, handler.RevisionCount);

        await PopulateGoogleAsync(credentials, "account-one");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rpc.EnableAsync(mode, null, null, "account-one", Ct));
        Assert.Equal(1, handler.FolderCount);
        Assert.Equal(0, handler.RevisionCount);

        await PopulateGoogleAsync(credentials, "account-two");
        Assert.Equal("uploaded", (await rpc.EnableAsync(mode, null, null, "account-two", Ct)).State);
        Assert.Equal(1, handler.FolderCount);
        Assert.Equal(1, handler.RevisionCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingGoogleSetupKeepsItsInitialRevisionAfterAnInterruptedUpload(bool driveSaved)
    {
        using var temporary = new TempDir();
        var settings = temporary.Combine("Settings");
        using var workspace = new Workspace(settings);
        using var handler = new DriveWorkspaceTransport();
        using var http = new HttpClient(handler);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var credentials = new MemoryCredentials();
        await PopulateGoogleAsync(credentials, "account-one");
        var google = new GoogleDriveAccount(credentials, CancelBrowser, "test-client", transport: http);
        await using var sync = new ProjectSyncWorkspace(workspace, credentials, googleAccount: google);
        var (chapter, scene) = await CreateNovelAsync(workspace, temporary.Path);
        const string mode = "google-drive-account";
        const string account = "account-one";
        if (driveSaved)
        {
            handler.AfterRevisionSaved = attempt.Cancel;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync.EnableAsync(mode, null, null, attempt.Token, account));
        }
        else
        {
            handler.RejectRevisionUpload = true;
            await Assert.ThrowsAnyAsync<IOException>(() => sync.EnableAsync(mode, null, null, Ct, account));
        }
        Assert.Equal("setup-pending", (await sync.GetStatusAsync(Ct)).State);
        Assert.Equal(1, handler.FolderCount);

        if (driveSaved)
        {
            handler.AfterRevisionSaved = null;
            var path = Assert.Single(Directory.GetFiles(Path.Combine(settings, "ProjectSync"), "*.json"));
            var original = await File.ReadAllTextAsync(path, Ct);
            var link = JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(original)!;
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(link with { Baseline = Guid.NewGuid() }), Ct);
            var mismatch = await Assert.ThrowsAsync<IOException>(() => sync.EnableAsync(mode, null, null, Ct, account));
            Assert.Contains("different initial revision", mismatch.Message);
            await File.WriteAllTextAsync(path, original, Ct);

            Assert.Equal("uploaded", (await sync.EnableAsync(mode, null, null, Ct, account)).State);
            Assert.Equal(1, handler.RevisionCount);
        }
        else
        {
            handler.RejectRevisionUpload = false;
            await workspace.Projects.WriteSceneContentAsync(chapter, scene, "<p>Changed after the upload failed</p>");
            var changed = await Assert.ThrowsAsync<IOException>(() => sync.EnableAsync(mode, null, null, Ct, account));
            Assert.Contains("working copy changed", changed.Message);
            Assert.Equal(0, handler.RevisionCount);
        }
    }

    private static Task CancelBrowser(Uri _, CancellationToken ct) =>
        throw new InvalidOperationException("Browser access declined in this test.");

    private static Task PopulateGoogleAsync(MemoryCredentials credentials, string account) =>
        credentials.WriteAsync("user-sync:google-drive", JsonSerializer.Serialize(new
        {
            ClientId = "test-client",
            User = new GoogleDriveUser(account, "owner@example.test"),
            RefreshToken = "test-refresh"
        }), Ct);

    private sealed class DriveWorkspaceTransport : HttpMessageHandler
    {
        private const string FolderMime = "application/vnd.google-apps.folder";
        private readonly Dictionary<string, (FileMetadata File, byte[]? Bytes)> files = [];
        private FileMetadata? upload;
        private int nextId;
        private bool failFolderLookup;

        public bool LoseFolderCreateResponse { get; set; }
        public bool RejectRevisionUpload { get; set; }
        public Action? AfterRevisionSaved { get; set; }
        public int FolderCount => files.Values.Count(value => value.File.mimeType == FolderMime);
        public int RevisionCount => files.Values.Count(value => value.Bytes is not null);
        public int RevisionListings { get; private set; }
        public int MediaReads { get; private set; }

        public void ChangeRevision(bool replace)
        {
            var (id, item) = files.First(pair => pair.Value.Bytes is not null);
            files.Remove(id);
            var changed = replace ? item.File with { id = $"drive-{++nextId}" } : item.File with { version = "2" };
            files.Add(changed.id, (changed, item.Bytes));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "oauth2.googleapis.com")
                return Reply(new { access_token = "fake-access", expires_in = 3600 });
            Assert.Equal("fake-access", request.Headers.Authorization?.Parameter);
            var query = HttpUtility.ParseQueryString(uri.Query);
            if (uri.AbsolutePath.EndsWith("/generateIds", StringComparison.Ordinal))
                return Reply(new { ids = new[] { $"drive-{++nextId}" } });
            if (request.Method == HttpMethod.Post)
                return await CreateAsync(request, uri.AbsolutePath, ct);
            if (request.Method == HttpMethod.Put)
                return await PublishAsync(request, ct);
            if (uri.AbsolutePath == "/drive/v3/files")
            {
                var projects = query["q"]!.Contains("appProperties", StringComparison.Ordinal);
                if (!projects)
                {
                    Assert.Contains("version", query["fields"]);
                    RevisionListings++;
                }
                return Reply(new { files = files.Values.Where(value =>
                    value.File.mimeType == FolderMime == projects)
                    .Select(value => value.File).ToArray() });
            }
            var id = uri.Segments[^1];
            var saved = files[id];
            if (failFolderLookup && saved.File.mimeType == FolderMime)
            {
                failFolderLookup = false;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            if (query["alt"] != "media") return Reply(saved.File);
            MediaReads++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(saved.Bytes!) };
        }

        private async Task<HttpResponseMessage> CreateAsync(HttpRequestMessage request, string path, CancellationToken ct)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = json.RootElement;
            var file = new FileMetadata(body.GetProperty("id").GetString()!, body.GetProperty("name").GetString()!,
                body.GetProperty("mimeType").GetString()!, null, DateTimeOffset.UtcNow, null);
            if (path == "/drive/v3/files")
            {
                file = file with { appProperties = new Dictionary<string, string> { ["novalistSyncProject"] = "1" } };
                if (!files.TryAdd(file.id, (file, null)))
                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                if (LoseFolderCreateResponse)
                {
                    LoseFolderCreateResponse = false;
                    failFolderLookup = true;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
                return Reply(file);
            }
            upload = file;
            var answer = new HttpResponseMessage(HttpStatusCode.OK);
            answer.Headers.Location = new Uri("https://www.googleapis.com/upload/drive/v3/files?upload_id=test-upload");
            return answer;
        }

        private async Task<HttpResponseMessage> PublishAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (RejectRevisionUpload) return new HttpResponseMessage(HttpStatusCode.BadRequest);
            var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
            var file = upload! with { size = bytes.LongLength.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            files.Add(file.id, (file, bytes));
            AfterRevisionSaved?.Invoke();
            ct.ThrowIfCancellationRequested();
            return Reply(file);
        }

        private static HttpResponseMessage Reply<T>(T payload) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        private sealed record FileMetadata(string id, string name, string mimeType,
            string? size, DateTimeOffset modifiedTime, Dictionary<string, string>? appProperties, string version = "1")
        {
            public bool trashed => false;
        }
    }
}
