using System.Text.Json;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Sync.Client;
using Novalist.Sync.Client.UserSync;
using NSubstitute;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed partial class ProjectSyncWorkspaceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CloudFoldersCarryOfflineEditsInBothDirectionsAndRetainConflictVersions()
    {
        const string mode = "folder";
        using var temporary = new TempDir();
        var provider = temporary.Combine("Cloud");
        Directory.CreateDirectory(provider);
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        await using var ownerSync = new ProjectSyncWorkspace(owner, Substitute.For<ICollaborationCredentials>());
        await using var guestSync = new ProjectSyncWorkspace(guest, Substitute.For<ICollaborationCredentials>());
        var ownerRpc = new ProjectSyncRpc(ownerSync);
        var guestRpc = new ProjectSyncRpc(guestSync);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        Assert.Equal("disabled", (await ownerRpc.StatusAsync(Ct)).State);
        Assert.Equal("disabled", (await guestRpc.StatusAsync(Ct)).State);
        var enabled = await ownerRpc.EnableAsync(mode, provider, null, ct: Ct);
        var folder = Assert.IsType<string>(enabled.Folder);
        Assert.StartsWith(provider, folder);
        Assert.Equal("uploaded", enabled.State);
        Assert.Equal(mode, (await ownerRpc.StatusAsync(Ct)).Mode);
        Assert.Single(Directory.GetFiles(folder, "*.nvsync"));

        var joined = await guestRpc.JoinAsync(mode, folder, null, temporary.Combine("Guest working copy"), ct: Ct);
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
        await Assert.ThrowsAsync<IOException>(() => ownerRpc.ResolveAsync(null, [Guid.NewGuid()], Ct));

        var use = Assert.Single(conflict.Versions!);
        var resolved = await ownerRpc.ResolveAsync(use, conflict.Versions!, Ct);
        Assert.Equal("downloaded", resolved.Status.State);
        Assert.Equal("<p>Guest additional text</p>", await ReadAsync(owner, chapter, scene));
        using var restored = new Workspace(temporary.Combine("Recovery settings"));
        await restored.OpenProjectAsync(Assert.IsType<string>(resolved.Status.RecoveryPath));
        Assert.Equal("<p>Owner offline text</p>", await ReadAsync(restored, chapter, scene));
        Assert.Equal("current", (await guestRpc.RunAsync(Ct)).Status.State);
        Assert.Equal("disabled", (await guestRpc.DisableAsync(Ct)).State);
        Assert.Equal(4, Directory.GetFiles(folder, "*.nvsync").Length);
        Assert.Equal("<p>Guest additional text</p>", await ReadAsync(guest, chapter, scene));
    }

    [Fact]
    public async Task SavedFolderLinksKeepTheirRevisionHistoryUnderTheSyncFolderLabel()
    {
        using var temporary = new TempDir();
        var provider = Directory.CreateDirectory(temporary.Combine("Storage")).FullName;
        var settings = temporary.Combine("Settings");
        using var workspace = new Workspace(settings);
        await using var sync = new ProjectSyncWorkspace(workspace, new MemoryCredentials());
        var (chapter, scene) = await CreateNovelAsync(workspace, temporary.Path);
        var folder = (await sync.EnableAsync("folder", provider, null, Ct)).Folder!;
        var linkPath = Assert.Single(Directory.GetFiles(Path.Combine(settings, "ProjectSync"), "*.json"));
        var link = JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(await File.ReadAllTextAsync(linkPath, Ct))!;

        foreach (var legacyMode in new[] { "icloud", "google-drive" })
        {
            await File.WriteAllTextAsync(linkPath, JsonSerializer.Serialize(link with { Mode = legacyMode }), Ct);
            var status = await sync.GetStatusAsync(Ct);
            Assert.Equal("ready", status.State);
            Assert.Equal("folder", status.Mode);
            Assert.Equal(folder, status.Folder);
            Assert.Equal("current", (await sync.SyncAsync(Ct)).Status.State);
        }

        await workspace.Projects.WriteSceneContentAsync(chapter, scene, "<p>Added to the existing history</p>");
        Assert.Equal("uploaded", (await sync.SyncAsync(Ct)).Status.State);
        var history = await new FolderUserSyncStore(folder).ListAsync(Ct);
        Assert.Equal(2, history.Count);
        Assert.Equal(link.Baseline, Assert.Single(UserSyncHistory.Heads(history)).ParentId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedCloudAccountLinksCanBeDisconnectedWithoutDeletingFiles(bool pendingJoin)
    {
        using var temporary = new TempDir();
        var provider = Directory.CreateDirectory(temporary.Combine("Storage")).FullName;
        var settings = temporary.Combine("Settings");
        using var workspace = new Workspace(settings);
        await using var sync = new ProjectSyncWorkspace(workspace, new MemoryCredentials());
        var (chapter, scene) = await CreateNovelAsync(workspace, temporary.Path);
        await Assert.ThrowsAsync<ArgumentException>(() => sync.EnableAsync("icloud-account", provider, null, Ct));
        var folder = (await sync.EnableAsync("folder", provider, null, Ct)).Folder!;
        var revisionFile = Assert.Single(Directory.GetFiles(folder));
        var initialRevision = await File.ReadAllBytesAsync(revisionFile, Ct);
        var linkPath = Assert.Single(Directory.GetFiles(Path.Combine(settings, "ProjectSync"), "*.json"));
        var link = JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(await File.ReadAllTextAsync(linkPath, Ct))!;
        await File.WriteAllTextAsync(linkPath, JsonSerializer.Serialize(link with { Mode = "icloud-account", PendingJoin = pendingJoin }), Ct);

        var unavailable = await sync.GetStatusAsync(Ct);
        Assert.Equal("unavailable", unavailable.State);
        Assert.Null(unavailable.Mode);
        Assert.Null(unavailable.Folder);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncAsync(Ct));
        Assert.Equal("disabled", (await sync.DisableAsync(Ct)).State);
        Assert.False(File.Exists(linkPath));
        Assert.Equal(initialRevision, await File.ReadAllBytesAsync(revisionFile, Ct));
        Assert.Equal("<p>Initial text</p>", await ReadAsync(workspace, chapter, scene));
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
            await Assert.ThrowsAsync<InvalidOperationException>(() => rpc.EnableAsync("devices", null, "192.0.2.5", ct: Ct));
            Assert.Equal("uploaded", (await rpc.EnableAsync("devices", null, "127.0.0.1", ct: Ct)).State);
            var code = await rpc.PairingCodeAsync(Ct);
            Assert.StartsWith("novalist-sync:", code);
            var joined = await guestRpc.JoinAsync("paired", null, code, temporary.Combine("Paired copy"), ct: Ct);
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
        await hostRpc.EnableAsync("devices", null, addresses[0], ct: Ct);
        var code = await hostRpc.PairingCodeAsync(Ct);
        await clientRpc.JoinAsync("paired", null, code, temporary.Combine("Paired copy"), ct: Ct);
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
    public async Task AnInterruptedCloudJoinResumesWithoutReplacingAnEditedWorkingCopy()
    {
        using var temporary = new TempDir();
        var provider = temporary.Combine("Provider");
        Directory.CreateDirectory(provider);
        var guestSettings = temporary.Combine("Guest settings");
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(guestSettings);
        await using var ownerSync = new ProjectSyncWorkspace(owner, new MemoryCredentials());
        await using var guestSync = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        var cloud = (await ownerSync.EnableAsync("folder", provider, null, Ct)).Folder!;
        var revision = Assert.Single(Directory.GetFiles(cloud));
        var parked = temporary.Combine("Revision held by provider");
        File.Move(revision, parked);
        var local = temporary.Combine("Guest copy");
        await Assert.ThrowsAsync<InvalidOperationException>(() => guestSync.JoinAsync("folder", cloud, null, local, Ct));
        var otherStorage = Directory.CreateDirectory(temporary.Combine("Other sync folder")).FullName;
        var changedBeforeDownload = await Assert.ThrowsAsync<InvalidOperationException>(
            () => guestSync.JoinAsync("folder", otherStorage, null, local, Ct));
        Assert.Contains("Choose a sync folder with one current project version", changedBeforeDownload.Message);
        File.Move(parked, revision);
        Assert.Equal("downloaded", (await guestSync.JoinAsync("folder", cloud, null, local, Ct)).Status.State);
        var alreadyJoined = await Assert.ThrowsAsync<InvalidOperationException>(
            () => guestSync.JoinAsync("folder", cloud, null, local, Ct));
        Assert.Contains("Open it from the bookshelf", alreadyJoined.Message);
        var configuration = Assert.Single(Directory.GetFiles(Path.Combine(guestSettings, "ProjectSync"), "*.json"));
        var installed = JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(await File.ReadAllTextAsync(configuration, Ct))!;
        await File.WriteAllTextAsync(configuration, JsonSerializer.Serialize(installed with { PendingJoin = true }), Ct);
        await guest.Projects.WriteSceneContentAsync(chapter, scene, "<p>Keep this local edit</p>");
        Assert.Equal("disabled", (await guestSync.GetStatusAsync(Ct)).State);
        var changedAfterDownload = await Assert.ThrowsAsync<InvalidOperationException>(
            () => guestSync.JoinAsync("paired", null, null, local, Ct));
        Assert.Contains("Resume with the original sync storage", changedAfterDownload.Message);
        await guestSync.JoinAsync("folder", cloud, null, local, Ct);
        Assert.Equal("<p>Keep this local edit</p>", await ReadAsync(guest, chapter, scene));
        Assert.Equal("uploaded", (await guestSync.SyncAsync(Ct)).Status.State);
    }

    [Fact]
    public async Task InvalidSetupCannotOverwriteExistingProjectsOrReconfigureAnActiveLink()
    {
        using var temporary = new TempDir();
        var provider = temporary.Combine("Provider");
        Directory.CreateDirectory(provider);
        using var owner = new Workspace(temporary.Combine("Settings"));
        await using var sync = new ProjectSyncWorkspace(owner, Substitute.For<ICollaborationCredentials>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncAsync(Ct));
        await CreateNovelAsync(owner, temporary.Path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncAsync(Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => sync.EnableAsync("other", provider, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => sync.EnableAsync("folder", null, null, Ct));
        await Assert.ThrowsAsync<IOException>(() => sync.EnableAsync("folder", owner.Projects.ProjectRoot, null, Ct));
        await Assert.ThrowsAsync<IOException>(() => sync.EnableAsync("folder", temporary.Combine("Missing"), null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => sync.JoinAsync("paired", null, "", temporary.Combine("New"), Ct));
        await Assert.ThrowsAsync<IOException>(() => sync.JoinAsync("folder", provider, null, owner.Projects.ProjectRoot!, Ct));
        await Assert.ThrowsAsync<IOException>(() => sync.JoinAsync("folder", provider, null, temporary.Combine("Missing", "New"), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.JoinAsync("folder", provider, null, temporary.Combine("Empty"), Ct));
        var configured = await sync.EnableAsync("folder", provider, null, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.EnableAsync("devices", null, null, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.PairingCodeAsync(Ct));
        var cloudCannotPair = await Assert.ThrowsAsync<InvalidOperationException>(() => sync.RepairAsync(null, null, Ct));
        Assert.Contains("My devices", cloudCannotPair.Message);
        Directory.Move(configured.Folder!, temporary.Combine("Disconnected drive"));
        await Assert.ThrowsAsync<IOException>(() => sync.SyncAsync(Ct));
    }

    [Fact]
    public async Task CloudSyncWorksThroughAProviderFileService()
    {
        using var temporary = new TempDir();
        var provider = temporary.Combine("Provider folder");
        Directory.CreateDirectory(provider);
        var files = Substitute.For<IFileService>();
        var system = new FileService();
        files.DirectoryExistsAsync(Arg.Any<string>()).Returns(call => system.DirectoryExistsAsync(call.Arg<string>()));
        files.CreateDirectoryAsync(Arg.Any<string>()).Returns(call => system.CreateDirectoryAsync(call.Arg<string>()));
        files.GetFileSizeAsync(Arg.Any<string>()).Returns(call => system.GetFileSizeAsync(call.Arg<string>()));
        files.GetLastWriteTimeUtcAsync(Arg.Any<string>()).Returns(call => system.GetLastWriteTimeUtcAsync(call.Arg<string>()));
        files.GetFilesAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(call =>
            system.GetFilesAsync(call.ArgAt<string>(0), call.ArgAt<string>(1), call.Arg<bool>()));
        files.ReadBytesAsync(Arg.Any<string>()).Returns(call => system.ReadBytesAsync(call.Arg<string>()));
        files.WriteBytesAsync(Arg.Any<string>(), Arg.Any<byte[]>()).Returns(call =>
            system.WriteBytesAsync(call.Arg<string>(), call.Arg<byte[]>()));
        files.MoveFileAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(call =>
            system.MoveFileAsync(call.ArgAt<string>(0), call.ArgAt<string>(1)));
        files.DeleteFileAsync(Arg.Any<string>()).Returns(call => system.DeleteFileAsync(call.Arg<string>()));
        var folder = new FolderUserSyncStore(provider, new ProjectSyncWorkspace.ProviderSyncFolder(files));
        using var workspace = new Workspace(temporary.Combine("Settings"));
        await CreateNovelAsync(workspace, temporary.Path);
        using var archive = new MemoryStream();
        var root = workspace.Projects.ProjectRoot!;
        await ProjectCheckpoint.CreateAsync(root, archive, () => ProjectContentSelection.Read(root), Ct);
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        archive.Position = 0;
        await folder.PublishAsync(revision, archive, Ct);
        Assert.Equal(revision, Assert.Single(await folder.ListAsync(Ct)));
        await using var opened = await folder.OpenAsync(revision.Id, Ct);
        await UserSyncCheckpoint.VerifyAsync(revision, opened, Ct);
    }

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
