using System.IO.Compression;
using System.Text.Json;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Sync.Client;
using Novalist.Sync.Client.UserSync;
using NSubstitute;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed partial class ProjectSyncWorkspaceTests
{
    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"author\":\"Writer\"}", true)]
    public async Task ShowTheDisagreementAfterASharedEdit(string settingsJson, bool blocked)
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        await using var host = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        await using var client = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        File.Delete(Path.Combine(owner.Projects.ProjectRoot!, ".novalist", "settings.json"));
        await host.EnableAsync("devices", null, "127.0.0.1", Ct);
        await client.JoinAsync("paired", null, await host.PairingCodeAsync(Ct), temporary.Combine("Guest copy"), Ct);
        var opening = new string('A', 850) + " ";
        await owner.WriteSceneAsync(chapter.Guid, scene.Id, "<p>" + opening + "left</p>", opening + "left");
        await guest.WriteSceneAsync(chapter.Guid, scene.Id, "<p>" + opening + "right</p>", opening + "right");
        await File.WriteAllTextAsync(Path.Combine(guest.Projects.ProjectRoot!, ".novalist", "settings.json"), settingsJson);
        Assert.Equal("uploaded", (await client.SyncAsync(Ct)).Status.State);
        var conflict = (await host.SyncAsync(Ct)).Status;
        var review = await host.ReviewAsync(conflict.Versions!, Ct);
        if (blocked) Assert.Equal("structure", review.Blocked);
        else
        {
            var row = Assert.Single(review.Scenes);
            Assert.EndsWith("left", row.Local);
            Assert.EndsWith("right", row.Remote);
            Assert.Equal("Initial text", row.Baseline);
        }
    }

    [Theory]
    [InlineData("local")]
    [InlineData("remote")]
    public async Task IndependentProseAndOverlaps(string keep)
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        await using var host = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        await using var client = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, first) = await CreateNovelAsync(owner, temporary.Path);
        var second = await owner.Projects.CreateSceneAsync(chapter.Guid, "Talk");
        var third = await owner.Projects.CreateSceneAsync(chapter.Guid, "Leave");
        await host.EnableAsync("devices", null, "127.0.0.1", Ct);
        await client.JoinAsync("paired", null, await host.PairingCodeAsync(Ct), temporary.Combine("Guest copy"), Ct);
        await owner.WriteSceneAsync(chapter.Guid, first.Id, "<p>Initial arrival</p>", "Initial arrival");
        await guest.WriteSceneAsync(chapter.Guid, second.Id, "<p>We talked</p>", "We talked");
        await guest.WriteSceneAsync(chapter.Guid, third.Id, "<p>Guest ending</p>", "Guest ending");
        await owner.WriteSceneAsync(chapter.Guid, third.Id, "<p>Host leaves</p>", "Host leaves");
        Assert.Equal("uploaded", (await client.SyncAsync(Ct)).Status.State);
        var conflict = (await host.SyncAsync(Ct)).Status;
        Assert.Equal("conflict", conflict.State);
        var rpc = new ProjectSyncRpc(host);
        var heads = conflict.Versions!;
        var source = Assert.Single(conflict.Sources!);
        Assert.Equal(Assert.Single(heads), source.Id);
        Assert.NotNull(source.PublishedAt);
        Assert.NotNull(source.SourceDevice);
        var review = await rpc.ReviewAsync(heads, Ct);
        Assert.Null(review.Blocked);
        Assert.Equal(["local", "remote", "both"], review.Scenes.Select(row => row.Change));
        Assert.Equal("Opening", review.Scenes[0].Chapter);
        Assert.Equal("Arrival", review.Scenes[0].Title);
        Assert.Equal("Initial text", review.Scenes[0].Baseline);
        Assert.Equal("Host leaves", review.Scenes[2].Local);
        Assert.Equal("Guest ending", review.Scenes[2].Remote);
        Assert.Empty(await ReadAsync(owner, chapter, second));
        var token = Assert.IsType<string>(review.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rpc.ReconcileAsync(heads, token, [], Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rpc.ReconcileAsync(heads, token, [new(third.Id, "neither")], Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rpc.ReconcileAsync(heads, token, [new(first.Id, "local")], Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rpc.ReconcileAsync(heads, token, [new(third.Id, "local"), new(third.Id, "remote")], Ct));
        Assert.Equal(2, Directory.GetFiles(HostRevisionFolder(owner), "*.nvsync").Length);

        var result = await rpc.ReconcileAsync(heads, token, [new(third.Id, keep)], Ct);
        Assert.NotNull(result.Project);
        Assert.Equal("uploaded", result.Status.State);
        Assert.Equal("<p>Initial arrival</p>", await ReadAsync(owner, chapter, first));
        Assert.Equal("<p>We talked</p>", await ReadAsync(owner, chapter, second));
        var ending = keep == "local" ? "<p>Host leaves</p>" : "<p>Guest ending</p>";
        Assert.Equal(ending, await ReadAsync(owner, chapter, third));
        Assert.Equal(2, owner.ResolveScene(chapter.Guid, second.Id).scene.WordCount);
        using var restored = new Workspace(temporary.Combine("Recovered settings"));
        await restored.OpenProjectAsync(Assert.IsType<string>(result.Status.RecoveryPath));
        Assert.Empty(await ReadAsync(restored, chapter, second));
        Assert.Equal("<p>Host leaves</p>", await ReadAsync(restored, chapter, third));
        var store = new FolderUserSyncStore(HostRevisionFolder(owner));
        Assert.Contains(await store.ListAsync(Ct), r => r.Id == heads.Single());
        Assert.Equal("downloaded", (await client.SyncAsync(Ct)).Status.State);
        Assert.Equal(ending, await ReadAsync(guest, chapter, third));
        Assert.Equal("<p>Initial arrival</p>", await ReadAsync(guest, chapter, first));
        Assert.Equal("current", (await host.SyncAsync(Ct)).Status.State);
        await Assert.ThrowsAsync<IOException>(() => rpc.ReviewAsync(heads, Ct));
    }

    [Fact]
    public async Task ReviewRefusesStaleLocalAndRemoteCopiesThenMergesIndependentChanges()
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        await using var host = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        await using var client = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, first) = await CreateNovelAsync(owner, temporary.Path);
        var second = await owner.Projects.CreateSceneAsync(chapter.Guid, "Talk");
        await host.EnableAsync("devices", null, "127.0.0.1", Ct);
        await client.JoinAsync("paired", null, await host.PairingCodeAsync(Ct), temporary.Combine("Guest copy"), Ct);
        await owner.WriteSceneAsync(chapter.Guid, first.Id, "<p>Owner</p>", "Owner");
        await guest.WriteSceneAsync(chapter.Guid, second.Id, "<p>Guest</p>", "Guest");
        await host.SyncAsync(Ct);
        var rpc = new ProjectSyncRpc(client);
        var heads = (await client.SyncAsync(Ct)).Status.Versions!;
        var review = await rpc.ReviewAsync(heads, Ct);
        Assert.Null(review.Blocked);
        await guest.WriteSceneAsync(chapter.Guid, second.Id, "<p>New local</p>", "New local");
        await Assert.ThrowsAsync<IOException>(() => rpc.ReconcileAsync(heads, review.Token!, [], Ct));
        var newer = await rpc.ReviewAsync(heads, Ct);
        await owner.WriteSceneAsync(chapter.Guid, first.Id, "<p>New remote</p>", "New remote");
        await host.SyncAsync(Ct);
        await Assert.ThrowsAsync<IOException>(() => rpc.ReconcileAsync(heads, newer.Token!, [], Ct));
        Assert.Equal("<p>New local</p>", await ReadAsync(guest, chapter, second));
        heads = (await client.SyncAsync(Ct)).Status.Versions!;
        review = await rpc.ReviewAsync(heads, Ct);
        var result = await rpc.ReconcileAsync(heads, review.Token!, [], Ct);
        Assert.NotNull(result.Status.RecoveryPath);
        Assert.Equal("<p>New remote</p>", await ReadAsync(guest, chapter, first));
        Assert.Equal("<p>New local</p>", await ReadAsync(guest, chapter, second));
    }

    [Theory]
    [InlineData("add")]
    [InlineData("delete")]
    [InlineData("metadata")]
    [InlineData("identity")]
    [InlineData("duplicate")]
    [InlineData("acts")]
    [InlineData("large")]
    [InlineData("filename")]
    public async Task UnsupportedSyncChangesDoNotWriteAnyResolution(string kind)
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        await using var host = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        await using var client = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, first) = await CreateNovelAsync(owner, temporary.Path);
        await host.EnableAsync("devices", null, "127.0.0.1", Ct);
        await client.JoinAsync("paired", null, await host.PairingCodeAsync(Ct), temporary.Combine("Guest copy"), Ct);
        await owner.WriteSceneAsync(chapter.Guid, first.Id, "<p>Local</p>", "Local");
        var path = guest.Projects.GetSceneFilePath(chapter, first);
        switch (kind)
        {
            case "add": await guest.Projects.CreateSceneAsync(chapter.Guid, "New"); break;
            case "delete": File.Delete(path); break;
            case "acts": await File.WriteAllTextAsync(Path.Combine(guest.Projects.ActiveDraftRoot!, "acts.json"), "[{}]", Ct); break;
            case "large":
                await using (var file = File.OpenWrite(path)) file.SetLength(33 * 1024 * 1024);
                break;
            case "filename":
                guest.ResolveScene(chapter.Guid, first.Id).scene.FileName = "another.novalist";
                await guest.Projects.SaveScenesAsync();
                break;
            case "metadata":
                guest.ResolveScene(chapter.Guid, first.Id).scene.Synopsis = "A new plan";
                await guest.Projects.SaveScenesAsync();
                break;
            case "identity": await File.WriteAllTextAsync(path, FileFrontMatter.Build("wrong") + "Changed", Ct); break;
            case "duplicate":
                await guest.WriteSceneAsync(chapter.Guid, first.Id, "<p>Guest</p>", "Guest");
                owner.Projects.ScenesManifest!.Chapters[chapter.Guid].Add(first);
                break;
        }
        Assert.Equal("uploaded", (await client.SyncAsync(Ct)).Status.State);
        var rpc = new ProjectSyncRpc(host);
        var heads = (await host.SyncAsync(Ct)).Status.Versions!;
        var review = await rpc.ReviewAsync(heads, Ct);
        Assert.NotNull(review.Blocked);
        if (kind == "large") Assert.Equal("size", review.Blocked);
        if (kind == "delete")
        {
            Assert.Equal("deletion", review.Blocked);
            Assert.Empty(review.MissingLocal!);
            Assert.EndsWith(first.FileName, Assert.Single(review.MissingRemote!));
        }
        Assert.Null(review.Token);
        Assert.Empty(review.Scenes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rpc.ReconcileAsync(heads, "invalid", [], Ct));
        Assert.Equal(2, Directory.GetFiles(HostRevisionFolder(owner), "*.nvsync").Length);
        Assert.Equal("<p>Local</p>", await ReadAsync(owner, chapter, first));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletedSceneRequiresAWholeCopyDecisionEvenWhenItsPathIsReused(bool deleteHere)
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        await using var host = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        await using var client = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, first) = await CreateNovelAsync(owner, temporary.Path);
        await host.EnableAsync("devices", null, "127.0.0.1", Ct);
        await client.JoinAsync("paired", null, await host.PairingCodeAsync(Ct), temporary.Combine("Guest copy"), Ct);
        var deleted = deleteHere ? owner : guest;
        var edited = deleteHere ? guest : owner;
        await deleted.Projects.DeleteSceneAsync(chapter.Guid, first.Id);
        var replacement = await deleted.Projects.CreateSceneAsync(chapter.Guid, "Replacement");
        Assert.Equal(first.FileName, replacement.FileName);
        await edited.WriteSceneAsync(chapter.Guid, first.Id, "<p>Keep me</p>", "Keep me");
        Assert.Equal("uploaded", (await client.SyncAsync(Ct)).Status.State);
        var heads = (await host.SyncAsync(Ct)).Status.Versions!;
        var review = await host.ReviewAsync(heads, Ct);
        Assert.Equal("deletion", review.Blocked);
        Assert.Null(review.Token);
        Assert.Equal($"Arrival · {first.Id}", Assert.Single((deleteHere ? review.MissingLocal : review.MissingRemote)!));
        Assert.Empty((deleteHere ? review.MissingRemote : review.MissingLocal)!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ReconcileAsync(heads, "invalid", [], Ct));
        Assert.Equal(2, Directory.GetFiles(HostRevisionFolder(owner), "*.nvsync").Length);
        Assert.Equal("<p>Keep me</p>", await ReadAsync(edited, chapter, first));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task WholeCopyDecisionRejectsEditsAndDeletionsAfterReview(bool keepLocal, bool blocked)
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        await using var host = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        await using var client = new ProjectSyncWorkspace(guest, new MemoryCredentials());
        var (chapter, first) = await CreateNovelAsync(owner, temporary.Path);
        var second = await owner.Projects.CreateSceneAsync(chapter.Guid, "Talk");
        var third = await owner.Projects.CreateSceneAsync(chapter.Guid, "Leave");
        await host.EnableAsync("devices", null, "127.0.0.1", Ct);
        await client.JoinAsync("paired", null, await host.PairingCodeAsync(Ct), temporary.Combine("Guest copy"), Ct);
        await owner.WriteSceneAsync(chapter.Guid, first.Id, "<p>Local</p>", "Local");
        await guest.WriteSceneAsync(chapter.Guid, first.Id, "<p>Remote</p>", "Remote");
        if (blocked) await guest.Projects.DeleteSceneAsync(chapter.Guid, second.Id);
        await client.SyncAsync(Ct);
        var rpc = new ProjectSyncRpc(host);
        var heads = (await host.SyncAsync(Ct)).Status.Versions!;
        Guid? choice = keepLocal ? null : heads.Single();
        var review = await rpc.ReviewAsync(heads, Ct);
        Assert.Equal(blocked ? "deletion" : null, review.Blocked);
        Assert.False(string.IsNullOrEmpty(review.WholeCopyToken));
        Assert.NotEqual(review.Token, review.WholeCopyToken);
        await Assert.ThrowsAsync<IOException>(() => rpc.ResolveAsync(choice, heads, review.Token ?? "", Ct));

        await owner.WriteSceneAsync(chapter.Guid, third.Id, "<p>New text</p>", "New text");
        var stale = await Assert.ThrowsAsync<IOException>(() => rpc.ResolveAsync(choice, heads, review.WholeCopyToken, Ct));
        Assert.Contains("changed since the review", stale.Message);
        Assert.Equal("<p>New text</p>", await ReadAsync(owner, chapter, third));
        var secondReview = await rpc.ReviewAsync(heads, Ct);
        await owner.Projects.DeleteSceneAsync(chapter.Guid, third.Id);
        await Assert.ThrowsAsync<IOException>(() => rpc.ResolveAsync(choice, heads, secondReview.WholeCopyToken, Ct));
        var fresh = await rpc.ReviewAsync(heads, Ct);
        Assert.Equal("deletion", fresh.Blocked);
        Assert.Equal(2, Directory.GetFiles(HostRevisionFolder(owner), "*.nvsync").Length);
        Assert.False(Directory.Exists(Path.Combine(owner.SettingsDirectory!, "ProjectSync", "Recovered")));
        Assert.Equal("<p>Local</p>", await ReadAsync(owner, chapter, first));
        Assert.Equal("<p>Remote</p>", await ReadAsync(guest, chapter, first));
        var result = await rpc.ResolveAsync(choice, heads, fresh.WholeCopyToken, Ct);
        Assert.Equal(keepLocal ? "uploaded" : "downloaded", result.Status.State);
        Assert.Equal(3, Directory.GetFiles(HostRevisionFolder(owner), "*.nvsync").Length);
    }

    [Fact]
    public async Task MultiplePublishedHeadsDoNotProvideAnUnambiguousSceneComparison()
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        await using var host = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await host.EnableAsync("devices", null, "127.0.0.1", Ct);
        var store = new FolderUserSyncStore(HostRevisionFolder(owner));
        var basis = Assert.Single(await store.ListAsync(Ct));
        foreach (var text in new[] { "One", "Two" })
        {
            await owner.Projects.WriteSceneContentAsync(chapter, scene, text);
            using var archive = await CaptureCheckpointAsync(owner);
            var revision = await UserSyncCheckpoint.DescribeAsync(archive, basis.Id, Ct);
            archive.Position = 0;
            await store.PublishAsync(revision, archive, Ct);
        }
        var conflict = await host.SyncAsync(Ct);
        Assert.Equal(2, conflict.Status.Versions!.Length);
        var review = await host.ReviewAsync(conflict.Status.Versions, Ct);
        Assert.Equal("history", review.Blocked);
        Assert.Null(review.Token);
        Assert.Empty(review.Scenes);
        Assert.False(string.IsNullOrEmpty(review.WholeCopyToken));
        await owner.Projects.WriteSceneContentAsync(chapter, scene, "<p>New local</p>");
        var heads = conflict.Status.Versions;
        await Assert.ThrowsAsync<IOException>(() => host.ResolveAsync(null, heads, review.WholeCopyToken, Ct));
        var updated = await host.ReviewAsync(heads, Ct);
        Assert.Equal("uploaded", (await host.ResolveAsync(null, [.. heads.Reverse()], updated.WholeCopyToken, Ct)).Status.State);
    }

    [Fact]
    public async Task ReconciliationRunsUnderTheWorkspaceTransitionAndRechecksTheCurrentLink()
    {
        Assert.True(WorkspaceCoordinator.ChangesWorkspace("projectSync/reconcile"));
        Assert.False(WorkspaceCoordinator.ChangesWorkspace("projectSync/review"));
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        using var guest = new Workspace(temporary.Combine("Guest settings"));
        var credentials = Substitute.For<ICollaborationCredentials>();
        string? secret = null;
        Action? onRead = null;
        credentials.WriteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            secret = call.ArgAt<string>(1);
            return Task.CompletedTask;
        });
        credentials.ReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            onRead?.Invoke();
            return Task.FromResult(secret);
        });
        await using var host = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        await using var client = new ProjectSyncWorkspace(guest, credentials);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await host.EnableAsync("devices", null, "127.0.0.1", Ct);
        await client.JoinAsync("paired", null, await host.PairingCodeAsync(Ct), temporary.Combine("Guest copy"), Ct);
        await owner.WriteSceneAsync(chapter.Guid, scene.Id, "<p>Remote</p>", "Remote");
        await guest.WriteSceneAsync(chapter.Guid, scene.Id, "<p>Local</p>", "Local");
        await host.SyncAsync(Ct);
        var heads = (await client.SyncAsync(Ct)).Status.Versions!;
        var review = await client.ReviewAsync(heads, Ct);
        var path = SettingsLinkPath(guest);
        var link = JsonSerializer.Deserialize<ProjectSyncWorkspace.Link>(await File.ReadAllTextAsync(path, Ct))!;
        onRead = () => File.WriteAllText(path, JsonSerializer.Serialize(link with { Id = Guid.NewGuid() }));
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            client.ReconcileAsync(heads, review.Token!, [new(scene.Id, "remote")], Ct));
        Assert.Contains("changed during review", failure.Message);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(link), Ct);
        await Assert.ThrowsAsync<IOException>(() => client.ResolveAsync(null, heads, review.WholeCopyToken, Ct));
        onRead = null;
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(link with { CloudName = "Different link" }), Ct);
        await Assert.ThrowsAsync<IOException>(() => client.ResolveAsync(heads.Single(), heads, review.WholeCopyToken, Ct));
        Assert.Equal(2, Directory.GetFiles(HostRevisionFolder(owner), "*.nvsync").Length);
        Assert.Equal("<p>Local</p>", await ReadAsync(guest, chapter, scene));
    }

    [Fact]
    public async Task SceneReviewVerifiesTheContentOfEachChangedFile()
    {
        using var temporary = new TempDir();
        using var owner = new Workspace(temporary.Combine("Owner settings"));
        await using var host = new ProjectSyncWorkspace(owner, new MemoryCredentials(), () => ["127.0.0.1"]);
        var (chapter, scene) = await CreateNovelAsync(owner, temporary.Path);
        await host.EnableAsync("devices", null, "127.0.0.1", Ct);
        var store = new FolderUserSyncStore(HostRevisionFolder(owner));
        var basis = Assert.Single(await store.ListAsync(Ct));
        await owner.Projects.WriteSceneContentAsync(chapter, scene, "<p>Remote</p>");
        using var archive = await CaptureCheckpointAsync(owner);
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = Assert.Single(zip.Entries, item => item.Name == scene.FileName);
            await using var content = entry.Open();
            content.Position = content.Length - 1;
            content.WriteByte(0);
        }
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, basis.Id, Ct);
        archive.Position = 0;
        await store.PublishAsync(revision, archive, Ct);
        await owner.Projects.WriteSceneContentAsync(chapter, scene, "<p>Local</p>");
        var heads = (await host.SyncAsync(Ct)).Status.Versions!;
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => host.ReviewAsync(heads, Ct));
        Assert.Contains("does not match", failure.Message);
        Assert.Equal("<p>Local</p>", await ReadAsync(owner, chapter, scene));
    }
}
