using System.Text.Json;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Sync.Client;
using Novalist.Sync.Client.UserSync;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed partial class ProjectSyncWorkspaceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PairedDevicesCarryOfflineEditsInBothDirectionsAndRetainConflictVersions()
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        await using var ownerSync = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var ownerRpc = new ProjectSyncRpc(ownerSync);
        var guestRpc = new ProjectSyncRpc(guestSync);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        Assert.Equal("disabled", (await ownerRpc.StatusAsync(Ct)).State);
        Assert.Equal("disabled", (await guestRpc.StatusAsync(Ct)).State);
        var enabled = await ownerRpc.EnableAsync("devices", null, "127.0.0.1", null, Ct);
        var storage = HostRevisionFolder(owner);
        Assert.Equal("uploaded", enabled.State);
        Assert.Equal("devices", (await ownerRpc.StatusAsync(Ct)).Mode);
        Assert.Single(Directory.GetFiles(storage, "*.nvsync"));

        var code = await ownerRpc.PairingCodeAsync(Ct);
        var joined = await guestRpc.JoinAsync("paired", null, code, temporary.Combine("Guest working copy"), null, Ct);
        Assert.Equal("downloaded", joined.Status.State);
        Assert.Equal(guest.Projects.ProjectRoot, joined.Project?.ProjectPath);
        Assert.Equal("<p>Initial text</p>", await ReadAsync(guest, chapter, scene));
        Assert.Equal("current", (await guestRpc.RunAsync(Ct)).Status.State);

        await owner.Projects.WriteSceneContentAsync(chapter, scene, "<p>Owner additional text</p>");
        Assert.Equal("uploaded", (await ownerRpc.RunAsync(Ct)).Status.State);
        Assert.Equal("downloaded", (await guestRpc.RunAsync(Ct)).Status.State);
        Assert.Equal("<p>Owner additional text</p>", await ReadAsync(guest, chapter, scene));

        await guest.Projects.WriteSceneContentAsync(chapter, scene, "<p>Guest additional text</p>");
        await owner.Projects.WriteSceneContentAsync(chapter, scene, "<p>Owner offline text</p>");
        Assert.Equal("uploaded", (await guestRpc.RunAsync(Ct)).Status.State);
        var conflict = (await ownerRpc.RunAsync(Ct)).Status;
        Assert.Equal("conflict", conflict.State);
        Assert.Equal("<p>Owner offline text</p>", await ReadAsync(owner, chapter, scene));
        var review = await ownerRpc.ReviewAsync(conflict.Versions!, Ct);
        await Assert.ThrowsAsync<IOException>(() => ownerRpc.ResolveAsync(null, [Guid.NewGuid()], review.WholeCopyToken, Ct));

        var use = Assert.Single(conflict.Versions!);
        var resolved = await ownerRpc.ResolveAsync(use, conflict.Versions!, review.WholeCopyToken, Ct);
        Assert.Equal("downloaded", resolved.Status.State);
        Assert.Equal("<p>Guest additional text</p>", await ReadAsync(owner, chapter, scene));
        using var restored = new Workspace(temporary.Combine("Recovery settings"));
        await restored.OpenProjectAsync(Assert.IsType<string>(resolved.Status.RecoveryPath));
        Assert.Equal("<p>Owner offline text</p>", await ReadAsync(restored, chapter, scene));
        Assert.Equal("current", (await guestRpc.RunAsync(Ct)).Status.State);
        Assert.Equal("disabled", (await guestRpc.DisableAsync(Ct)).State);
        Assert.Equal(4, Directory.GetFiles(storage, "*.nvsync").Length);
        Assert.Equal("<p>Guest additional text</p>", await ReadAsync(guest, chapter, scene));
    }

    [Fact]
    public async Task DevicePairingCanReconnectAfterRestartAndTransferEdits()
    {
        using var temporary = new TempDir();
        var ownerSettings = temporary.Combine("Owner settings");
        using var owner = new Workspace(ownerSettings);
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        var hostSecrets = new MemoryCredentials();
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var guestRpc = new ProjectSyncRpc(guestSync);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);

        await using (var hostSync = new ProjectSyncWorkspace(owner, hostSecrets, () => ["127.0.0.1"]))
        {
            var rpc = new ProjectSyncRpc(hostSync);
            _ = rpc.Addresses();
            await Assert.ThrowsAsync<InvalidOperationException>(() => rpc.EnableAsync("devices", null, "192.0.2.5", null, Ct));
            Assert.Equal("uploaded", (await rpc.EnableAsync("devices", null, "127.0.0.1", null, Ct)).State);
            var code = await rpc.PairingCodeAsync(Ct);
            Assert.StartsWith("novalist-sync:", code);
            var joined = await guestRpc.JoinAsync("paired", null, code, temporary.Combine("Paired copy"), null, Ct);
            Assert.Equal("downloaded", joined.Status.State);
            Assert.Equal("<p>Initial text</p>", await ReadAsync(guest, chapter, scene));
        }

        await guest.Projects.WriteSceneContentAsync(chapter, scene, "<p>Edited offline on phone</p>");
        await using var restarted = new ProjectSyncWorkspace(owner, hostSecrets, () => ["127.0.0.1"]);
        Assert.Equal("current", (await restarted.SyncAsync(Ct)).Status.State);
        Assert.Equal("uploaded", (await guestRpc.RunAsync(Ct)).Status.State);
        Assert.Equal("downloaded", (await restarted.SyncAsync(Ct)).Status.State);
        Assert.Equal("<p>Edited offline on phone</p>", await ReadAsync(owner, chapter, scene));
        Assert.Equal("disabled", (await restarted.DisableAsync(Ct)).State);
        Assert.Empty(hostSecrets.Values);
    }

    [Fact]
    public async Task PairedDeviceCanRepairTheAddressWithoutStartingANewProjectHistory()
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        string[] addresses = ["127.0.0.1"];
        await using var host = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => addresses);
        await using var client = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var hostRpc = new ProjectSyncRpc(host);
        var clientRpc = new ProjectSyncRpc(client);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await hostRpc.EnableAsync("devices", null, addresses[0], null, Ct);
        var code = await hostRpc.PairingCodeAsync(Ct);
        await clientRpc.JoinAsync("paired", null, code, temporary.Combine("Paired copy"), null, Ct);
        await guest.Projects.WriteSceneContentAsync(chapter, scene, "<p>New after the network changed</p>");

        addresses = ["127.0.0.2"];
        Assert.Equal("ready", (await hostRpc.RepairAsync(addresses[0], null, Ct)).State);
        var updatedCode = await hostRpc.PairingCodeAsync(Ct);
        Assert.Equal("ready", (await clientRpc.RepairAsync(null, updatedCode, Ct)).State);
        Assert.Equal("uploaded", (await clientRpc.RunAsync(Ct)).Status.State);
        Assert.Equal("downloaded", (await hostRpc.RunAsync(Ct)).Status.State);
        Assert.Equal("<p>New after the network changed</p>", await ReadAsync(owner, chapter, scene));
        await clientRpc.DisableAsync(Ct);
    }

    [Fact]
    public async Task AnInterruptedPairingResumesWithoutReplacingAnEditedWorkingCopy()
    {
        using var temporary = new TempDir();
        var guestSettings = temporary.Combine("Guest settings");
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(guestSettings);
        await using var ownerSync = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await ownerSync.EnableAsync("devices", null, "127.0.0.1", Ct);
        var code = await ownerSync.PairingCodeAsync(Ct);
        var revision = Assert.Single(Directory.GetFiles(HostRevisionFolder(owner), "*.nvsync"));
        var parked = temporary.Combine("Revision temporarily unavailable");
        File.Move(revision, parked);
        var local = temporary.Combine("Guest copy");
        var pending = await Assert.ThrowsAsync<InvalidOperationException>(() => guestSync.JoinAsync("paired", null, code, local, Ct));
        Assert.Contains("does not have one current project version", pending.Message);
        File.Move(parked, revision);
        Assert.Equal("downloaded", (await guestSync.JoinAsync("paired", null, null, local, Ct)).Status.State);
        var alreadyJoined = await Assert.ThrowsAsync<InvalidOperationException>(
            () => guestSync.JoinAsync("paired", null, null, local, Ct));
        Assert.Contains("Open it from the bookshelf", alreadyJoined.Message);
        var config = SettingsLinkPath(guest);
        var installed = JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(await File.ReadAllTextAsync(config, Ct))!;
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(installed with { PendingJoin = true }), Ct);
        await guest.Projects.WriteSceneContentAsync(chapter, scene, "<p>Keep this local edit</p>");
        Assert.Equal("disabled", (await guestSync.GetStatusAsync(Ct)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => guestSync.DisableAsync(Ct));
        await guestSync.JoinAsync("paired", null, null, local, Ct);
        Assert.Equal("<p>Keep this local edit</p>", await ReadAsync(guest, chapter, scene));
        Assert.Equal("uploaded", (await guestSync.SyncAsync(Ct)).Status.State);
    }

    [Fact]
    public async Task InvalidSetupCannotOverwriteExistingProjectsOrReconfigureAnActiveLink()
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Settings"));
        await using var sync = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncAsync(Ct));
        await CreateNovelAsync(owner, temporary.Path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.DisableAsync(Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => sync.EnableAsync("other", null, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => sync.EnableAsync("devices", temporary.Path, "127.0.0.1", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => sync.JoinAsync("paired", null, "", temporary.Combine("New"), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => sync.JoinAsync("paired", temporary.Path, "", temporary.Combine("New"), Ct));
        await Assert.ThrowsAsync<IOException>(() => sync.JoinAsync("paired", null, null, owner.Projects.ProjectRoot!, Ct));
        await Assert.ThrowsAsync<IOException>(() => sync.JoinAsync("paired", null, null, temporary.Combine("Missing", "New"), Ct));
        await sync.EnableAsync("devices", null, "127.0.0.1", Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.EnableAsync("devices", null, "127.0.0.1", Ct));
        Assert.Equal("ready", (await sync.GetStatusAsync(Ct)).State);

        var settings = SettingsLinkPath(owner);
        var hosted = JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(await File.ReadAllTextAsync(settings, Ct))!;
        var unexpectedPendingHost = JsonSerializer.Serialize(hosted with { PendingJoin = true });
        await File.WriteAllTextAsync(settings, unexpectedPendingHost, Ct);
        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sync.JoinAsync("paired", null, null, owner.Projects.ProjectRoot!, Ct));
        Assert.Contains("Choose another local folder", blocked.Message);
        Assert.Equal(unexpectedPendingHost, await File.ReadAllTextAsync(settings, Ct));
    }

    [Theory]
    [InlineData("icloud", false)]
    [InlineData("google-drive", false)]
    [InlineData("icloud", true)]
    public async Task RemovedFolderLinksCanBeDisconnectedWithoutDeletingWorkingFilesOrRevisions(string mode, bool pendingJoin)
    {
        using var temporary = new TempDir();
        using var workspace = new Workspace(temporary.Combine("Settings"));
        await using var sync = new ProjectSyncWorkspace(workspace, new MemoryCredentials(), () => ["127.0.0.1"]);
        var (chapter, scene) = await CreateNovelAsync(workspace, temporary.Path);
        var folder = Directory.CreateDirectory(temporary.Combine("Previous sync folder")).FullName;
        var destination = temporary.Combine("Another working copy");
        await Assert.ThrowsAsync<ArgumentException>(() => sync.EnableAsync(mode, folder, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => sync.JoinAsync(mode, folder, null, destination, Ct));
        Assert.False(Directory.Exists(destination));
        Assert.Empty(Directory.GetFiles(folder));

        var store = new FolderUserSyncStore(folder);
        using var archive = await CaptureCheckpointAsync(workspace);
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        archive.Position = 0;
        await store.PublishAsync(revision, archive, Ct);
        var revisionFile = Assert.Single(Directory.GetFiles(folder, "*.nvsync"));
        var contents = await File.ReadAllBytesAsync(revisionFile, Ct);
        var config = SettingsLinkPath(workspace);
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new
        {
            Id = Guid.NewGuid(), Mode = mode, Folder = folder, Baseline = revision.Id, PendingJoin = pendingJoin
        }), Ct);
        await workspace.Projects.WriteSceneContentAsync(chapter, scene, "<p>Local edits were never synced</p>");

        var legacy = await sync.GetStatusAsync(Ct);
        Assert.Null(legacy.Mode);
        Assert.Equal("folder-unavailable", legacy.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.EnableAsync("devices", null, "127.0.0.1", Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.PairingCodeAsync(Ct));
        Assert.Equal("disabled", (await sync.DisableAsync(Ct)).State);
        Assert.False(File.Exists(config));
        Assert.Equal(contents, await File.ReadAllBytesAsync(revisionFile, Ct));
        Assert.Equal("<p>Local edits were never synced</p>", await ReadAsync(workspace, chapter, scene));
        Assert.Equal("uploaded", (await sync.EnableAsync("devices", null, "127.0.0.1", Ct)).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnfinishedFolderJoinCanBeReplacedOnlyAfterPairingSucceeds(bool destinationExists)
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        await using var ownerSync = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await ownerSync.EnableAsync("devices", null, "127.0.0.1", Ct);
        var code = await ownerSync.PairingCodeAsync(Ct);
        var destination = temporary.Combine("Guest working copy");
        var config = SettingsLinkPath(guest, destination);
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        var oldLink = JsonSerializer.Serialize(new
        {
            Id = Guid.NewGuid(), Mode = "google-drive", Folder = "Previous storage", PendingJoin = true
        });
        await File.WriteAllTextAsync(config, oldLink, Ct);

        if (destinationExists)
        {
            Directory.CreateDirectory(destination);
            var existingFile = Path.Combine(destination, "Existing work.txt");
            await File.WriteAllTextAsync(existingFile, "Keep this work", Ct);
            var blocked = await Assert.ThrowsAsync<InvalidOperationException>(
                () => guestSync.JoinAsync("paired", null, code, destination, Ct));
            Assert.Contains("turn off the old folder sync setup first", blocked.Message);
            Assert.Equal("Keep this work", await File.ReadAllTextAsync(existingFile, Ct));
            Assert.Equal(oldLink, await File.ReadAllTextAsync(config, Ct));
            File.Delete(existingFile);
        }

        await Assert.ThrowsAsync<InvalidDataException>(
            () => guestSync.JoinAsync("paired", null, "invalid pairing code", destination, Ct));
        Assert.Equal(oldLink, await File.ReadAllTextAsync(config, Ct));
        Assert.Equal(destinationExists, Directory.Exists(destination));
        if (destinationExists) Assert.Empty(Directory.EnumerateFileSystemEntries(destination));

        Assert.Equal("downloaded", (await guestSync.JoinAsync("paired", null, code, destination, Ct)).Status.State);
        var paired = JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(await File.ReadAllTextAsync(config, Ct))!;
        Assert.Equal("paired", paired.Mode);
        Assert.False(paired.PendingJoin);
        Assert.Equal("<p>Initial text</p>", await ReadAsync(guest, chapter, scene));
    }

    private static string HostRevisionFolder(Workspace host) =>
        Assert.Single(Directory.GetDirectories(Path.Combine(host.SettingsDirectory!, "ProjectSync", "Devices")));

    private static async Task<(ChapterData, SceneData)> CreateNovelAsync(Workspace workspace, string parent)
    {
        await workspace.Projects.CreateProjectAsync(parent, "Novel", "Book");
        var chapter = await workspace.Projects.CreateChapterAsync("Opening");
        var scene = await workspace.Projects.CreateSceneAsync(chapter.Guid, "Arrival");
        await workspace.Projects.WriteSceneContentAsync(chapter, scene, "<p>Initial text</p>");
        return (chapter, scene);
    }

    private static async Task<string> ReadAsync(Workspace workspace, ChapterData chapter, SceneData scene) =>
        FileFrontMatter.Strip(await workspace.Projects.ReadSceneContentAsync(chapter, scene));

    private sealed class MemoryCredentials : ICollaborationCredentials
    {
        public Dictionary<string, string> Values { get; } = [];
        public Task<string?> ReadAsync(string key, CancellationToken ct) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task WriteAsync(string key, string value, CancellationToken ct) { Values[key] = value; return Task.CompletedTask; }
        public Task RemoveAsync(string key, CancellationToken ct) { Values.Remove(key); return Task.CompletedTask; }
    }
}
