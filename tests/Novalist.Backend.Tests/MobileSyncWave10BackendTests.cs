using System.Text.Json;
using Nerdbank.Streams;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Sync.Client;
using Novalist.Sync.Client.Tests;
using StreamJsonRpc;
using Xunit;

namespace Novalist.Backend.Tests;

[Collection("BackendStatics")]
public sealed class MobileSyncWave10BackendTests
{
    [Fact]
    public async Task ProjectRecentUsesCachedReadsAndYieldsWorkspaceGateWhileProbing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDir();
        var projectDir = temp.Combine("ShelfBook");
        var seeder = new ProjectService(new FileService());
        await seeder.CreateProjectAsync(temp.Path, "ShelfBook", "Book");

        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var files = new BlockingCacheFileService(projectDir, probeEntered, probeRelease);

        using var workspace = new Workspace(temp.Combine("settings"), fileService: files);
        workspace.Settings.Settings.RecentProjects.Add(new RecentProject { Name = "ShelfBook", Path = projectDir, ProjectId = seeder.CurrentProject!.Id });
        workspace.Settings.Settings.RecentProjects.Add(new RecentProject { Name = "Gone", Path = temp.Combine("GoneProject"), ProjectId = "gone-id" });
        await workspace.Settings.SaveAsync();

        var (serverStream, clientStream) = FullDuplexStream.CreatePair();
        using var host = new BackendHost(workspace);
        host.Attach(serverStream, serverStream);
        var formatter = new SystemTextJsonFormatter();
        formatter.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();

        Assert.True(ReadOnlyFileCachePolicy.AllowsCachedReads("project/recent"));

        var recentTask = client.InvokeAsync<RecentProjectDto[]>("project/recent", true);
        try
        {
            await probeEntered.Task.WaitAsync(TestWait.Deadline, ct);
            // system/barrier must NOT starve behind the slow project/recent scan.
            await client.InvokeAsync("system/barrier").WaitAsync(TestWait.Deadline, ct);
        }
        finally
        {
            probeRelease.TrySetResult();
        }

        var recents = await recentTask.WaitAsync(TestWait.Deadline, ct);
        Assert.Single(recents);
        Assert.Equal("ShelfBook", recents[0].Name);
        Assert.True(files.SawCachedReadDuringProbe);
        Assert.True(files.FreshReadsEntered > 0);
    }

    [Fact]
    public async Task ProjectRecentAppliesRelocationsAfterReacquiringWorkspaceGate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDir();
        var movedParent = temp.Combine("new-container");
        var seeder = new ProjectService(new FileService());
        await seeder.CreateProjectAsync(movedParent, "Relocated", "Book");
        var newRoot = seeder.ProjectRoot!;
        var oldRoot = temp.Combine("old-container", "Relocated");

        var resolver = new StubPathResolver(oldRoot, newRoot);
        using var workspace = new Workspace(temp.Combine("settings"), storedPaths: resolver);
        workspace.Settings.Settings.RecentProjects.Add(new RecentProject { Name = "Relocated", Path = oldRoot, ProjectId = seeder.CurrentProject!.Id });
        await workspace.Settings.SaveAsync();

        var (serverStream, clientStream) = FullDuplexStream.CreatePair();
        using var host = new BackendHost(workspace);
        host.Attach(serverStream, serverStream);
        var formatter = new SystemTextJsonFormatter();
        formatter.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        using var client = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        client.StartListening();

        var recents = await client.InvokeAsync<RecentProjectDto[]>("project/recent", true);
        var entry = Assert.Single(recents);
        Assert.Equal(newRoot, entry.Path);
        Assert.Equal(newRoot, Assert.Single(workspace.Settings.Settings.RecentProjects).Path);
    }

    [Fact]
    public async Task PeerCollaborationAndIndependentCopyRouteThroughCustomFileService()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDir();
        var hostFiles = new DelegatingFileService();
        var guestFiles = new DelegatingFileService();

        await using var host = new PeerDesktop(temp.Combine("host-settings"), hostFiles);
        await using var guest = new PeerDesktop(temp.Combine("guest-settings"), guestFiles);

        await host.Workspace.Projects.CreateProjectAsync(temp.Path, "MobileBook", "Book");
        var chapter = await host.Workspace.Projects.CreateChapterAsync("Chapter 1");
        var scene = await host.Workspace.Projects.CreateSceneAsync(chapter.Guid, "Scene 1");
        await host.Workspace.Projects.WriteSceneContentAsync(chapter, scene, "<p>Mobile peer prose.</p>");

        var hosted = await host.Rpc.HostPeerAsync("127.0.0.1", 0, "Owner", ct);
        Assert.True(hosted.IsOwner);
        var invitation = await host.Rpc.InviteAsync(DateTimeOffset.UtcNow.AddHours(1), ct);

        var guestDest = temp.Combine("GuestCopy");
        var joined = await guest.Rpc.JoinPeerAsync(invitation, guestDest, "Guest", ct);
        Assert.False(joined.IsOwner);
        Assert.Equal("<p>Mobile peer prose.</p>", FileFrontMatter.Strip(await guest.Workspace.Projects.ReadSceneContentAsync(chapter, scene)));
        Assert.True(hostFiles.ReadCount > 0);
        Assert.True(guestFiles.WriteCount > 0);

        // Exercise SyncFileServiceAdapter's DeleteDirectoryAsync directly as well.
        var probeDir = temp.Combine("adapter-delete-probe");
        await guest.Workspace.SyncFileSystem.CreateDirectoryAsync(probeDir, ct);
        Assert.True(guest.Workspace.SyncFileSystem.DirectoryExists(probeDir));
        await guest.Workspace.SyncFileSystem.DeleteDirectoryAsync(probeDir, recursive: true, ct);
        Assert.False(guest.Workspace.SyncFileSystem.DirectoryExists(probeDir));

        await guest.Rpc.EndAsync();
        await host.Rpc.EndAsync();

        // Independent copy over custom IFileService: reject nested and existing targets, then succeed.
        await Assert.ThrowsAsync<IOException>(() =>
            guest.Rpc.CreateIndependentCopyAsync(Path.Combine(guestDest, "Nested"), ct));
        await Assert.ThrowsAsync<IOException>(() =>
            guest.Rpc.CreateIndependentCopyAsync(guestDest, ct));
        var existingFile = temp.Combine("occupied-file");
        await File.WriteAllTextAsync(existingFile, "taken", ct);
        await Assert.ThrowsAsync<IOException>(() =>
            guest.Rpc.CreateIndependentCopyAsync(existingFile, ct));

        var independentDest = temp.Combine("IndependentMobileCopy");
        await guest.Rpc.CreateIndependentCopyAsync(independentDest, ct);
        var loaded = await new ProjectService(new FileService()).LoadProjectAsync(independentDest);
        Assert.NotEqual(guest.Workspace.Projects.CurrentProject!.Id, loaded.Id);
        Assert.Equal("MobileBook", loaded.Name);
    }

    [Fact]
    public async Task HostedAndRelaySavedConnectionsMigrateAcrossContainerRelocationWithoutStealingLiveCopies()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDir();
        await using var identity = await TestIdentityProvider.StartAsync(ct);
        await using var persistent = await PersistentSessionServer.StartAsync(identity.Authority, ct);
        await using var relay = await HostedSessionServer.StartAsync(identity.Authority, ct);

        var oldContainer = temp.Combine("container-old");
        var newContainer = temp.Combine("container-new");
        var copyContainer = temp.Combine("container-copy");
        var customFiles = new DelegatingFileService();

        await using var desktop = new HostedDesktop(temp.Combine("desktop-settings"), identity, fileService: customFiles);
        var creator = new ProjectService(new FileService());
        await creator.CreateProjectAsync(oldContainer, "Novel", "Book");
        var oldRoot = creator.ProjectRoot!;

        // 1. Save persistent hosted connection for oldRoot.
        await desktop.Rpc.InvokeAsync("project/open", oldRoot);
        await desktop.SignInAsync(persistent.Address);
        var persistentSession = await desktop.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/create", persistent.Address);
        await desktop.Rpc.InvokeAsync("collaboration/end");

        // Also test HostedProjectWorkspace.JoinAsync rejects existing directory/file via custom IFileService.
        var occupiedDir = temp.Combine("occupied-hosted-dir");
        Directory.CreateDirectory(occupiedDir);
        await Assert.ThrowsAsync<RemoteInvocationException>(() =>
            desktop.Rpc.InvokeAsync("collaboration/persistent/join", persistent.Address, "invalid", occupiedDir));
        var occupiedFile = temp.Combine("occupied-hosted-file");
        await File.WriteAllTextAsync(occupiedFile, "taken", ct);
        await Assert.ThrowsAsync<RemoteInvocationException>(() =>
            desktop.Rpc.InvokeAsync("collaboration/persistent/join", persistent.Address, "invalid", occupiedFile));

        // 2. Save relay peer connection for oldRoot.
        await using var relayHost = new HostedDesktop(temp.Combine("relay-host-settings"), identity);
        await relayHost.Rpc.InvokeAsync("project/open", oldRoot);
        await relayHost.SignInAsync(relay.Address);
        await relayHost.Rpc.InvokeAsync("collaboration/create", relay.Address);
        var relayInvite = await relayHost.Rpc.InvokeAsync<string>("collaboration/invite", DateTimeOffset.UtcNow.AddHours(1));
        await desktop.SignInAsync(relay.Address);
        await desktop.Rpc.InvokeAsync("collaboration/join", relay.Address, relayInvite, oldRoot);
        await desktop.Rpc.InvokeAsync("collaboration/end");
        await relayHost.Rpc.InvokeAsync("collaboration/end");

        // 3. Create a live duplicate copy with the same ProjectMetadata.Id while oldRoot still exists.
        // Neither persistent nor relay resume should steal the saved connection from the live original.
        var copyRoot = Path.Combine(copyContainer, "Novel");
        CopyDirectory(oldRoot, copyRoot);
        await desktop.Rpc.InvokeAsync("project/open", copyRoot);
        Assert.Null(await desktop.Rpc.InvokeAsync<SavedHostedProjectDto?>("collaboration/saved"));

        // 4. Add a corrupt JSON file in persistent projects dir to ensure scanner skips invalid entries cleanly.
        var projectsDir = Path.Combine(temp.Combine("desktop-settings"), "Collaboration", "persistent", "projects");
        await File.WriteAllTextAsync(Path.Combine(projectsDir, "0000-corrupt.json"), "{not-valid-json", ct);
        await File.WriteAllTextAsync(Path.Combine(projectsDir, "0001-wrong-version.json"),
            """{"Version":2,"SessionId":"00000000-0000-0000-0000-000000000000","ProjectId":"00000000-0000-0000-0000-000000000000","Server":"https://example.test/","DeviceId":"00000000-0000-0000-0000-000000000000","Root":"/missing","LocalProjectId":"other","Checkpoint":{"Id":"00000000-0000-0000-0000-000000000000","Sha256":"","Length":0,"KeyWrap":[]},"RecoveryPath":null,"Epoch":0}""", ct);

        // 5. Simulate iOS container UUID move: move oldRoot -> newRoot (oldRoot no longer exists!).
        await desktop.Rpc.InvokeAsync("project/close");
        Directory.CreateDirectory(newContainer);
        var newRoot = Path.Combine(newContainer, "Novel");
        Directory.Move(oldRoot, newRoot);

        await desktop.Rpc.InvokeAsync("project/open", newRoot);
        var saved = await desktop.Rpc.InvokeAsync<SavedHostedProjectDto?>("collaboration/saved");
        Assert.NotNull(saved);
        Assert.Equal("persistent", saved.Mode);

        // Persistent saved connection was also migrated to newRoot and resumes cleanly!
        var resumed = await desktop.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/resume");
        Assert.Equal(persistentSession.ProjectId, resumed.ProjectId);
        await desktop.Rpc.InvokeAsync("collaboration/end");

        // Fresh desktop with no projects directory returns null for saved.
        await using var emptyDesktop = new HostedDesktop(temp.Combine("empty-settings"), identity, fileService: customFiles);
        await emptyDesktop.Rpc.InvokeAsync("project/open", newRoot);
        Assert.Null(await emptyDesktop.Rpc.InvokeAsync<SavedHostedProjectDto?>("collaboration/saved"));
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
    }

    private sealed class StubPathResolver(string oldPath, string newPath) : IStoredPathResolver
    {
        public string? Resolve(string storedPath) => storedPath == oldPath ? newPath : null;
        public void Release(string resolvedPath) { }
    }

    private sealed class BlockingCacheFileService(
        string trackedRoot,
        TaskCompletionSource entered,
        TaskCompletionSource release) : IFileService, IFileReadCache
    {
        private readonly FileService _inner = new();
        private readonly AsyncLocal<bool?> _cached = new();
        private int _blocked;

        public bool SawCachedReadDuringProbe { get; private set; }
        public int FreshReadsEntered { get; private set; }

        public IDisposable UseCachedReads()
        {
            var prev = _cached.Value;
            _cached.Value = true;
            return new Scope(() => _cached.Value = prev);
        }

        public IDisposable UseFreshReads()
        {
            var prev = _cached.Value;
            _cached.Value = false;
            FreshReadsEntered++;
            return new Scope(() => _cached.Value = prev);
        }

        private async Task MaybeBlockAsync(string path)
        {
            if (path.StartsWith(trackedRoot, StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref _blocked, 1) == 0)
            {
                SawCachedReadDuringProbe = _cached.Value is true;
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }
        }

        public async Task<string> ReadTextAsync(string path) { await MaybeBlockAsync(path); return await _inner.ReadTextAsync(path); }
        public Task WriteTextAsync(string path, string content) => _inner.WriteTextAsync(path, content);
        public async Task<byte[]> ReadBytesAsync(string path) { await MaybeBlockAsync(path); return await _inner.ReadBytesAsync(path); }
        public Task WriteBytesAsync(string path, byte[] bytes) => _inner.WriteBytesAsync(path, bytes);
        public async Task<bool> ExistsAsync(string path) { await MaybeBlockAsync(path); return await _inner.ExistsAsync(path); }
        public Task<bool> DirectoryExistsAsync(string path) => _inner.DirectoryExistsAsync(path);
        public Task CreateDirectoryAsync(string path) => _inner.CreateDirectoryAsync(path);
        public Task<IReadOnlyList<string>> GetFilesAsync(string directory, string pattern = "*", bool recursive = false) => _inner.GetFilesAsync(directory, pattern, recursive);
        public Task<IReadOnlyList<string>> GetDirectoriesAsync(string directory) => _inner.GetDirectoriesAsync(directory);
        public Task DeleteFileAsync(string path) => _inner.DeleteFileAsync(path);
        public Task DeleteDirectoryAsync(string path, bool recursive = true) => _inner.DeleteDirectoryAsync(path, recursive);
        public Task MoveFileAsync(string oldPath, string newPath) => _inner.MoveFileAsync(oldPath, newPath);
        public Task MoveDirectoryAsync(string oldPath, string newPath) => _inner.MoveDirectoryAsync(oldPath, newPath);
        public Task<long> GetFileSizeAsync(string path) => _inner.GetFileSizeAsync(path);
        public Task<DateTime> GetLastWriteTimeUtcAsync(string path) => _inner.GetLastWriteTimeUtcAsync(path);
        public string CombinePath(params string[] parts) => _inner.CombinePath(parts);
        public string GetFileName(string path) => _inner.GetFileName(path);
        public string GetFileNameWithoutExtension(string path) => _inner.GetFileNameWithoutExtension(path);
        public string GetDirectoryName(string path) => _inner.GetDirectoryName(path);

        private sealed class Scope(Action restore) : IDisposable
        {
            public void Dispose() => restore();
        }
    }

    private sealed class DelegatingFileService : IFileService
    {
        private readonly FileService _inner = new();
        public int ReadCount { get; private set; }
        public int WriteCount { get; private set; }

        public Task<string> ReadTextAsync(string path) { ReadCount++; return _inner.ReadTextAsync(path); }
        public Task WriteTextAsync(string path, string content) { WriteCount++; return _inner.WriteTextAsync(path, content); }
        public Task<byte[]> ReadBytesAsync(string path) { ReadCount++; return _inner.ReadBytesAsync(path); }
        public Task WriteBytesAsync(string path, byte[] bytes) { WriteCount++; return _inner.WriteBytesAsync(path, bytes); }
        public Task<bool> ExistsAsync(string path) => _inner.ExistsAsync(path);
        public Task<bool> DirectoryExistsAsync(string path) => _inner.DirectoryExistsAsync(path);
        public Task CreateDirectoryAsync(string path) => _inner.CreateDirectoryAsync(path);
        public Task<IReadOnlyList<string>> GetFilesAsync(string directory, string pattern = "*", bool recursive = false) => _inner.GetFilesAsync(directory, pattern, recursive);
        public Task<IReadOnlyList<string>> GetDirectoriesAsync(string directory) => _inner.GetDirectoriesAsync(directory);
        public Task DeleteFileAsync(string path) => _inner.DeleteFileAsync(path);
        public Task DeleteDirectoryAsync(string path, bool recursive = true) => _inner.DeleteDirectoryAsync(path, recursive);
        public Task MoveFileAsync(string oldPath, string newPath) => _inner.MoveFileAsync(oldPath, newPath);
        public Task MoveDirectoryAsync(string oldPath, string newPath) => _inner.MoveDirectoryAsync(oldPath, newPath);
        public Task<long> GetFileSizeAsync(string path) => _inner.GetFileSizeAsync(path);
        public Task<DateTime> GetLastWriteTimeUtcAsync(string path) => _inner.GetLastWriteTimeUtcAsync(path);
        public string CombinePath(params string[] parts) => _inner.CombinePath(parts);
        public string GetFileName(string path) => _inner.GetFileName(path);
        public string GetFileNameWithoutExtension(string path) => _inner.GetFileNameWithoutExtension(path);
        public string GetDirectoryName(string path) => _inner.GetDirectoryName(path);
    }

    private sealed class PeerDesktop : IAsyncDisposable
    {
        private readonly Dictionary<string, string> _credentials = [];
        private readonly Dictionary<Guid, string> _html = [];
        public Workspace Workspace { get; }
        public CollaborationRpc Rpc { get; }

        public PeerDesktop(string settings, IFileService files)
        {
            Workspace = new Workspace(settings, fileService: files);
            Workspace.CreateSharedDocuments = id => new DesktopSceneDocuments(id, SceneDocumentsAsync);
            Workspace.PeerProjects = new PeerProjectWorkspace(Workspace, new MemoryCredentials(_credentials));
            Rpc = new CollaborationRpc(Workspace);
        }

        private Task<JsonElement> SceneDocumentsAsync(object parameters, CancellationToken ct)
        {
            var request = JsonSerializer.SerializeToElement(parameters);
            var action = request.GetProperty("action").GetString();
            if (action == "capture")
            {
                var content = _html[request.GetProperty("id").GetGuid()];
                var snapshot = content.StartsWith("text:", StringComparison.Ordinal)
                    ? new SharedSceneSnapshot(System.Text.Encoding.UTF8.GetBytes(content), [], null, null) { Text = content[5..] }
                    : new SharedSceneSnapshot(System.Text.Encoding.UTF8.GetBytes(content), [], content, null);
                return Task.FromResult(JsonSerializer.SerializeToElement(snapshot));
            }
            if (action == "execute")
            {
                var command = request.GetProperty("command");
                var id = command.GetProperty("id").GetGuid();
                switch (command.GetProperty("kind").GetString())
                {
                    case "seed": _html[id] = command.GetProperty("html").GetString() ?? ""; break;
                    case "seedText": _html[id] = "text:" + command.GetProperty("text").GetString(); break;
                    case "load": _html[id] = System.Text.Encoding.UTF8.GetString(command.GetProperty("state").GetBytesFromBase64()); break;
                    case "receive": return Task.FromResult(JsonSerializer.SerializeToElement(new SceneApplyResult(true, [])));
                }
            }
            return Task.FromResult(JsonSerializer.SerializeToElement<object?>(null));
        }

        public async ValueTask DisposeAsync()
        {
            await Rpc.EndAsync();
            Workspace.PeerProjects?.Dispose();
            Workspace.Dispose();
        }
    }

    private sealed class MemoryCredentials(Dictionary<string, string> store) : ICollaborationCredentials
    {
        public Task<string?> ReadAsync(string key, CancellationToken ct) => Task.FromResult(store.GetValueOrDefault(key));
        public Task WriteAsync(string key, string value, CancellationToken ct) { store[key] = value; return Task.CompletedTask; }
        public Task RemoveAsync(string key, CancellationToken ct) { store.Remove(key); return Task.CompletedTask; }
    }
}
