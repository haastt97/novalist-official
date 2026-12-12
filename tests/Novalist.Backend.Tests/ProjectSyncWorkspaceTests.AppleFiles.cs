using System.Text.Json;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed partial class ProjectSyncWorkspaceTests
{
    [Fact]
    public async Task AppleFileOperationsUseTheAccountBoundNativeContract()
    {
        Assert.Null(ProjectSyncWorkspace.AppleFiles(false, (_, _, _) => throw new InvalidOperationException()));
        var called = new List<string>();
        var operations = Assert.IsType<ProjectSyncWorkspace.AppleFileOperations>(
            ProjectSyncWorkspace.AppleFiles(true, (method, parameters, ct) =>
            {
                Assert.Equal(Ct, ct);
                var json = JsonSerializer.SerializeToElement(parameters);
                Assert.Equal("icloud-test-account", json.GetProperty("accountId").GetString());
                Assert.Equal("Novel (1234abcd Novalist Sync)", json.GetProperty("projectFolder").GetString());
                called.Add(method);
                return Task.FromResult(method switch
                {
                    "collaboration/icloudList" => JsonSerializer.SerializeToElement(new[] { "revision.nvsync" }),
                    "collaboration/icloudPrepareRead" => JsonSerializer.SerializeToElement(false),
                    "collaboration/icloudCommit" => JsonSerializer.SerializeToElement(true),
                    _ => throw new InvalidOperationException(method)
                });
            }));
        Assert.Equal(["revision.nvsync"], await operations.List("icloud-test-account", "Novel (1234abcd Novalist Sync)", Ct));
        Assert.False(await operations.PrepareRead("icloud-test-account", "Novel (1234abcd Novalist Sync)", "revision.nvsync", Ct));
        await operations.Commit("icloud-test-account", "Novel (1234abcd Novalist Sync)", "revision.nvsync", "local-spool", Ct);
        Assert.Equal(["collaboration/icloudList", "collaboration/icloudPrepareRead", "collaboration/icloudCommit"], called);
        var missing = ProjectSyncWorkspace.AppleFiles(true, (_, _, _) => Task.FromResult(JsonSerializer.SerializeToElement<string?>(null)))!;
        await Assert.ThrowsAsync<IOException>(() => missing.List("account", null, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppleCloudMetadataDiscoversAProjectBeforeTheFilesAreDownloaded(bool hasPlaceholder)
    {
        using var temporary = new TempDir();
        var publisherDrive = Directory.CreateDirectory(temporary.Combine("Publisher iCloud")).FullName;
        var receiverDrive = Directory.CreateDirectory(temporary.Combine("Receiver iCloud")).FullName;
        using var publisher = new Workspace(temporary.Combine("Publisher settings"));
        using var receiver = new Workspace(temporary.Combine("Receiver settings"));
        var uploaded = new Dictionary<string, string>();
        var downloaded = false;
        var publisherFiles = new ProjectSyncWorkspace.AppleFileOperations(
            (_, project, _) => Task.FromResult(project is null ? uploaded.Values.Select(Path.GetDirectoryName)
                .Select(Path.GetFileName).OfType<string>().Distinct().ToArray() : uploaded.Keys.ToArray()),
            (_, _, _, _) => Task.FromResult(true),
            (_, project, revision, spool, ct) =>
            {
                Assert.Equal(CancellationToken.None, ct);
                Assert.StartsWith(".novalist-icloud-", Path.GetFileName(spool));
                var destination = Path.Combine(publisherDrive, project, revision);
                File.Copy(spool, destination, overwrite: false);
                uploaded.Add(revision, destination);
                return Task.CompletedTask;
            });
        var receiverFiles = publisherFiles with
        {
            PrepareRead = (_, project, revision, _) =>
            {
                if (downloaded) return Task.FromResult(true);
                var target = Directory.CreateDirectory(Path.Combine(receiverDrive, project)).FullName;
                File.Copy(uploaded[revision], Path.Combine(target, revision), overwrite: true);
                downloaded = true;
                return Task.FromResult(false);
            }
        };
        await using var ownerSync = new ProjectSyncWorkspace(publisher, new MemoryCredentials(),
            appleFolder: _ => Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(publisherDrive, "publisher-account")),
            appleFiles: publisherFiles);
        await using var receiverSync = new ProjectSyncWorkspace(receiver, new MemoryCredentials(),
            appleFolder: _ => Task.FromResult(new ProjectSyncWorkspace.AppleDriveFolder(receiverDrive, "receiver-account")),
            appleFiles: receiverFiles);
        var (chapter, scene) = await CreateNovelAsync(publisher, temporary.Path);
        const string mode = "icloud-account";
        await ownerSync.EnableAsync(mode, null, null, Ct);
        var project = Assert.Single(await receiverSync.ListCloudProjectsAsync(mode, null, Ct));
        Assert.Empty(Directory.EnumerateFileSystemEntries(receiverDrive));
        if (hasPlaceholder)
        {
            var onDisk = Directory.CreateDirectory(Path.Combine(receiverDrive, project.Id));
            await File.WriteAllBytesAsync(Path.Combine(onDisk.FullName, Assert.Single(uploaded.Keys)), [], Ct);
        }
        var local = temporary.Combine("Receiver working copy");
        var waiting = await Assert.ThrowsAsync<IOException>(() => receiverSync.JoinAsync(mode, project.Id, null, local, Ct));
        Assert.Contains("downloading", waiting.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(downloaded);
        var joined = await receiverSync.JoinAsync(mode, project.Id, null, local, Ct);
        Assert.Equal("downloaded", joined.Status.State);
        Assert.Equal("<p>Initial text</p>", await ReadAsync(receiver, chapter, scene));
    }
    [Fact]
    public async Task AppleCloudStageWriterFailureRemovesThePrivateSpool()
    {
        using var temporary = new TempDir();
        var files = new ProjectSyncWorkspace.AppleFileOperations(
            (_, _, _) => Task.FromResult(Array.Empty<string>()),
            (_, _, _, _) => Task.FromResult(true),
            (_, _, _, _, _) => throw new InvalidOperationException("Failed spools cannot be committed."));
        var drive = new ProjectSyncWorkspace.AppleAccountSyncFolder(temporary.Path, "Novel (1234abcd Novalist Sync)", "account", files);
        string? spool = null;
        await Assert.ThrowsAsync<IOException>(() => drive.StageAsync(Path.Combine(temporary.Path, "stage"), (output, _) =>
        {
            spool = Assert.IsType<FileStream>(output).Name;
            Assert.True(File.Exists(spool));
            throw new IOException("The fixture stopped writing.");
        }, Ct));

        Assert.NotNull(spool);
        Assert.False(File.Exists(spool));
    }
}
