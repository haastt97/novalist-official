using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Services;
using Novalist.Sync.Client;
using Novalist.Sync.Client.UserSync;
using NSubstitute;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed partial class ProjectSyncWorkspaceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncomingSyncDoesNotReplaceChangesMadeWhilePreparingTheWorkspace(bool switchedProject)
    {
        using var temporary = new TempDir();
        var provider = temporary.Combine("Provider");
        Directory.CreateDirectory(provider);
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        using var other = new Workspace(temporary.Combine("Other settings"));
        await using var ownerSync = new ProjectSyncWorkspace(owner, new MemoryCredentials());
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await other.Projects.CreateProjectAsync(temporary.Path, "Other novel", "Book");
        var otherRoot = other.Projects.ProjectRoot!;
        var cloud = (await ownerSync.EnableAsync("folder", provider, null, Ct)).Folder!;
        var local = temporary.Combine("Guest copy");
        await guestSync.JoinAsync("folder", cloud, null, local, Ct);
        await owner.Projects.WriteSceneContentAsync(chapter, scene, "<p>Incoming edit</p>");
        Assert.Equal("uploaded", (await ownerSync.SyncAsync(Ct)).Status.State);

        using var gate = new SemaphoreSlim(1, 1);
        var coordinator = new WorkspaceCoordinator(guest, gate);
        guest.Coordinator = coordinator;
        coordinator.Validate(new("1", 0, null), "project/getState");
        coordinator.Notify = async (method, payload) =>
        {
            var token = JsonSerializer.SerializeToElement(payload).GetProperty("token").GetString()!;
            if (method == "workspace/prepare")
            {
                if (switchedProject) await guest.OpenProjectAsync(otherRoot);
                else await guest.Projects.WriteSceneContentAsync(chapter, scene, "<p>Saved while preparing</p>");
                coordinator.Prepared(token, true, null);
            }
            else if (method == "workspace/changed") coordinator.Applied(token);
        };
        if (switchedProject)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => guestSync.SyncAsync(Ct));
            Assert.Contains("project changed while sync was waiting", error.Message);
            Assert.Equal(otherRoot, guest.Projects.ProjectRoot);
            await guest.OpenProjectAsync(local);
            Assert.Equal("<p>Initial text</p>", await ReadAsync(guest, chapter, scene));
        }
        else
        {
            var error = await Assert.ThrowsAsync<IOException>(() => guestSync.SyncAsync(Ct));
            Assert.Contains("project changed during sync", error.Message);
            Assert.Equal("<p>Saved while preparing</p>", await ReadAsync(guest, chapter, scene));
        }
    }

    [Fact]
    public async Task KeepingLocalEditsPublishesAResolutionAndRejectsAStaleConflictAction()
    {
        using var temporary = new TempDir();
        var provider = temporary.Combine("Provider");
        Directory.CreateDirectory(provider);
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        await using var ownerSync = new ProjectSyncWorkspace(owner, new MemoryCredentials());
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        var cloud = (await ownerSync.EnableAsync("folder", provider, null, Ct)).Folder!;
        await guestSync.JoinAsync("folder", cloud, null, temporary.Combine("Guest copy"), Ct);
        var store = new FolderUserSyncStore(cloud);
        var initialHead = Assert.Single(UserSyncHistory.Heads(await store.ListAsync(Ct)));
        var stale = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ownerSync.ResolveAsync(null, [initialHead.Id], Ct));
        Assert.Contains("no longer in conflict", stale.Message);

        await guest.Projects.WriteSceneContentAsync(chapter, scene, "<p>Remote edit</p>");
        await owner.Projects.WriteSceneContentAsync(chapter, scene, "<p>Keep my edit</p>");
        Assert.Equal("uploaded", (await guestSync.SyncAsync(Ct)).Status.State);
        var conflict = (await ownerSync.SyncAsync(Ct)).Status;
        Assert.Equal("conflict", conflict.State);
        var result = await ownerSync.ResolveAsync(null, conflict.Versions!, Ct);
        Assert.Equal("uploaded", result.Status.State);
        Assert.Null(result.Status.RecoveryPath);
        Assert.Null(result.Project);
        Assert.Equal("downloaded", (await guestSync.SyncAsync(Ct)).Status.State);
        Assert.Equal("<p>Keep my edit</p>", await ReadAsync(guest, chapter, scene));
        Assert.Equal(3, (await store.ListAsync(Ct)).Count);
    }

    [Fact]
    public async Task FailedCaptureLeavesNoPartialCloudSetupOrTemporaryArchive()
    {
        using var temporary = new TempDir();
        var provider = temporary.Combine("Provider");
        Directory.CreateDirectory(provider);
        var settings = temporary.Combine("Settings");
        using var owner = new Workspace(settings);
        await using var sync = new ProjectSyncWorkspace(owner, new MemoryCredentials());
        await CreateNovelAsync(owner, temporary.Path);
        var metadata = Path.Combine(owner.Projects.ProjectRoot!, ".novalist", "project.json");
        var original = await File.ReadAllTextAsync(metadata, Ct);

        File.Delete(metadata);
        var missing = await Assert.ThrowsAsync<IOException>(() => sync.EnableAsync("folder", provider, null, Ct));
        Assert.Contains("Use a local working copy", missing.Message);
        await File.WriteAllTextAsync(metadata, "{", Ct);
        await Assert.ThrowsAnyAsync<JsonException>(() => sync.EnableAsync("folder", provider, null, Ct));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(settings, "ProjectSync")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(provider));
        Assert.Equal("disabled", (await sync.GetStatusAsync(Ct)).State);

        await File.WriteAllTextAsync(metadata, original, Ct);
        Assert.Equal("uploaded", (await sync.EnableAsync("folder", provider, null, Ct)).State);
    }

    [Fact]
    public async Task ProviderRejectsArchivesAboveTheMobileSizeLimitBeforeReadingOrWriting()
    {
        const long oversized = 128L * 1024 * 1024 + 1;
        var files = Substitute.For<IFileService>();
        files.GetFileSizeAsync("archive").Returns(oversized);
        var folder = new ProjectSyncWorkspace.ProviderSyncFolder(files);

        var read = await Assert.ThrowsAsync<IOException>(() => folder.OpenReadAsync("archive", Ct));
        Assert.Contains("too large", read.Message);
        await files.DidNotReceive().ReadBytesAsync(Arg.Any<string>());
        var write = await Assert.ThrowsAsync<IOException>(() => folder.StageAsync("archive", (spool, _) =>
        {
            spool.SetLength(oversized);
            return Task.CompletedTask;
        }, Ct));
        Assert.Contains("too large", write.Message);
        await files.DidNotReceive().WriteBytesAsync(Arg.Any<string>(), Arg.Any<byte[]>());
    }

    [Fact]
    public async Task InterruptedPeerArchiveTransferCanRetryWithoutAPartialWorkingCopy()
    {
        using var temporary = new TempDir();
        var settings = temporary.Combine("Guest settings");
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(settings);
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        using var archive = await CaptureCheckpointAsync(owner);
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        var bytes = archive.ToArray();
        var interrupted = true;
        var storage = Substitute.For<IUserSyncStore>();
        storage.ListAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<UserSyncRevision>>([revision]));
        storage.OpenAsync(revision.Id, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<Stream>(
            interrupted ? new InterruptedArchive(bytes) : new MemoryStream(bytes, writable: false)));
        await using var host = PeerSyncHost.Start(storage, new IPEndPoint(IPAddress.Loopback, 0), PeerSyncHostIdentity.Create());
        var code = host.CreatePairingCode(IPAddress.Loopback);
        var local = temporary.Combine("Guest copy");

        await Assert.ThrowsAnyAsync<IOException>(() => guestSync.JoinAsync("paired", null, code, local, Ct));
        Assert.False(Directory.Exists(local));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(settings, "ProjectSync"), "*.checkpoint"));
        interrupted = false;
        Assert.Equal("downloaded", (await guestSync.JoinAsync("paired", null, null, local, Ct)).Status.State);
        Assert.Equal("<p>Initial text</p>", await ReadAsync(guest, chapter, scene));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedJoinCannotAdoptALocalFolderWithAnUnverifiedIdentity(bool missingArchiveIdentity)
    {
        using var temporary = new TempDir();
        var provider = temporary.Combine("Provider");
        Directory.CreateDirectory(provider);
        var guestSettings = temporary.Combine("Guest settings");
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(guestSettings);
        await using var ownerSync = new ProjectSyncWorkspace(owner, new MemoryCredentials());
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        await CreateNovelAsync(owner, temporary.Path);
        var cloud = (await ownerSync.EnableAsync("folder", provider, null, Ct)).Folder!;
        var local = temporary.Combine("Guest copy");
        await guestSync.JoinAsync("folder", cloud, null, local, Ct);
        var config = Assert.Single(Directory.GetFiles(Path.Combine(guestSettings, "ProjectSync"), "*.json"));
        var link = JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(await File.ReadAllTextAsync(config, Ct))!;
        if (missingArchiveIdentity)
        {
            using var archive = await CaptureCheckpointAsync(owner);
            using (var zip = new ZipArchive(archive, ZipArchiveMode.Update, leaveOpen: true))
            {
                zip.GetEntry("files/.novalist/project.json")!.Delete();
                zip.CreateEntry("files/unrelated.json");
            }
            var revision = await UserSyncCheckpoint.DescribeAsync(archive, link.Baseline, Ct);
            archive.Position = 0;
            await new FolderUserSyncStore(cloud).PublishAsync(revision, archive, Ct);
            link = link with { Baseline = revision.Id };
        }
        else
        {
            var metadata = Path.Combine(local, ".novalist", "project.json");
            var project = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(await File.ReadAllTextAsync(metadata, Ct))!;
            project["id"] = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(metadata, JsonSerializer.Serialize(project), Ct);
        }
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(link with { PendingJoin = true }), Ct);

        var error = await Record.ExceptionAsync(() => guestSync.JoinAsync("folder", cloud, null, local, Ct));
        if (missingArchiveIdentity)
            Assert.Contains("no valid project identity", Assert.IsType<InvalidDataException>(error).Message);
        else
            Assert.Contains("belongs to another project", Assert.IsType<IOException>(error).Message);
        Assert.True(JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(await File.ReadAllTextAsync(config, Ct))!.PendingJoin);
    }

    [Fact]
    public async Task RepairRejectsADifferentHostAndTheSameHostWithoutTheRevisionHistory()
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        var secrets = new MemoryCredentials();
        await using var host = new ProjectSyncWorkspace(owner, secrets, () => ["127.0.0.1"]);
        await using var client = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        await CreateNovelAsync(owner, temporary.Path);
        await host.EnableAsync("devices", null, "127.0.0.1", Ct);
        await client.JoinAsync("paired", null, await host.PairingCodeAsync(Ct), temporary.Combine("Guest copy"), Ct);
        Assert.Equal("ready", (await host.RepairAsync("127.0.0.1", null, Ct)).State);
        var empty = temporary.Combine("Empty host storage");
        Directory.CreateDirectory(empty);
        var store = new FolderUserSyncStore(empty);
        await using var unrelated = PeerSyncHost.Start(store, new IPEndPoint(IPAddress.Loopback, 0), PeerSyncHostIdentity.Create());
        var wrongHost = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.RepairAsync(null, unrelated.CreatePairingCode(IPAddress.Loopback), Ct));
        Assert.Contains("different sync host", wrongHost.Message);

        var identity = JsonSerializer.Deserialize<PeerSyncHostIdentity>(Assert.Single(secrets.Values).Value)!;
        await using var missingHistory = PeerSyncHost.Start(store, new IPEndPoint(IPAddress.Loopback, 0), identity);
        var noHistory = await Assert.ThrowsAsync<IOException>(
            () => client.RepairAsync(null, missingHistory.CreatePairingCode(IPAddress.Loopback), Ct));
        Assert.Contains("does not have this project’s revision history", noHistory.Message);
        Assert.Equal("current", (await client.SyncAsync(Ct)).Status.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASettingsPublicationFailureDoesNotActivateTheNewPeerEndpoint(bool repairing)
    {
        using var temporary = new TempDir();
        var settings = temporary.Combine("Settings");
        using var owner = new Workspace(settings);
        var credentialStore = Substitute.For<ICollaborationCredentials>();
        string? identity = null;
        Action? beforeRead = null;
        Action? beforeWrite = null;
        credentialStore.WriteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            identity = call.ArgAt<string>(1);
            beforeWrite?.Invoke();
            return Task.CompletedTask;
        });
        credentialStore.ReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            beforeRead?.Invoke();
            return Task.FromResult(identity);
        });
        await using var sync = new ProjectSyncWorkspace(owner, credentialStore, () => ["127.0.0.1", "127.0.0.2"]);
        await CreateNovelAsync(owner, temporary.Path);
        var root = owner.Projects.ProjectRoot!;
        var normalizedRoot = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedRoot))) + ".json";
        var config = Path.Combine(settings, "ProjectSync", name);
        var restore = temporary.Combine("Original configuration");

        if (repairing)
        {
            await sync.EnableAsync("devices", null, "127.0.0.1", Ct);
            beforeRead = () =>
            {
                File.Move(config, restore);
                Directory.CreateDirectory(config);
            };
        }
        else beforeWrite = () => Directory.CreateDirectory(config);
        try
        {
            var failure = await Record.ExceptionAsync(() => repairing
                ? sync.RepairAsync("127.0.0.2", null, Ct)
                : sync.EnableAsync("devices", null, "127.0.0.1", Ct));
            Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(settings, "ProjectSync"), "*.tmp"));
        }
        finally
        {
            beforeRead = beforeWrite = null;
            if (Directory.Exists(config)) Directory.Delete(config);
            if (File.Exists(restore)) File.Move(restore, config);
        }
        if (repairing)
        {
            Assert.Equal("ready", (await sync.GetStatusAsync(Ct)).State);
            var access = await PeerSyncClient.PairAsync(await sync.PairingCodeAsync(Ct), Ct);
            Assert.Equal("127.0.0.1", access.Address);
            Assert.Single(await new PeerSyncClient(access).ListAsync(Ct));
        }
        else Assert.Equal("disabled", (await sync.GetStatusAsync(Ct)).State);
    }

    private static async Task<MemoryStream> CaptureCheckpointAsync(Workspace workspace)
    {
        var root = workspace.Projects.ProjectRoot!;
        var archive = new MemoryStream();
        await ProjectCheckpoint.CreateAsync(root, archive, () => ProjectContentSelection.Read(root), Ct);
        archive.Position = 0;
        return archive;
    }

    private sealed class InterruptedArchive(byte[] contents) : MemoryStream(contents, writable: false)
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            var prefix = new byte[8];
            await ReadExactlyAsync(prefix, cancellationToken);
            await destination.WriteAsync(prefix, cancellationToken);
            throw new IOException("Storage disconnected during transfer.");
        }
    }
}
