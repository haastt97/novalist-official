using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NSubstitute;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class WritingBackupTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly FileService _files = new();
    private readonly string _root;
    private readonly BackupService _backups;
    private readonly WritingOperationJournal _journal;

    public WritingBackupTests()
    {
        _root = _temp.Combine("project");
        var project = Substitute.For<IProjectService>();
        project.ProjectRoot.Returns(_root);
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { BackupEnabled = true });
        _backups = new(project, _files, new ArchiveService(), settings, _temp.Combine("backups"));
        _journal = new(_root, _files);
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task CancellingWhileAnotherWriterHoldsTheLockFileAllowsTheNextSave()
    {
        var root = Path.Combine(new DirectoryInfo(_temp.Path).Root.FullName, "novalist-lock-test-" + Guid.NewGuid().ToString("N"));
        var identity = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? root.ToUpperInvariant() : root;
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))) + ".lock";
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Novalist", "WritingLocks");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        try
        {
            Task<IDisposable> retry;
            using (File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using var cancellation = new CancellationTokenSource();
                var waiting = WritingJournalGate.EnterAsync(root, _files, cancellation.Token);
                Assert.False(waiting.IsCompleted);
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TestWait.Deadline));
                retry = WritingJournalGate.EnterAsync(root, _files);
                Assert.False(retry.IsCompleted);
            }
            using var next = await retry.WaitAsync(TestWait.Deadline);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task CoordinatedBackupRejectsALinkedProjectBeforeClaimingStorage()
    {
        Directory.CreateDirectory(_root);
        var alias = _temp.Combine("project-link");
        Directory.CreateSymbolicLink(alias, _root);
        try
        {
            var backups = _temp.Combine("backups");
            var storage = new BackupStorage(new CoordinatedFileService(new RecordingFileCoordinator()));
            await Assert.ThrowsAsync<IOException>(() => storage.ResolveAsync(alias, backups));
            Assert.False(Directory.Exists(backups));
        }
        finally { Directory.Delete(alias); }
    }

    [Fact]
    public async Task GateSerializesLinkedPathsAndAllowsIndependentProjects()
    {
        Directory.CreateDirectory(_root);
        var link = _temp.Combine("alias");
        Directory.CreateSymbolicLink(link, _root);
        try
        {
            var project = Path.Combine(_root, "book");
            Directory.CreateDirectory(project);
            using var held = await WritingJournalGate.EnterAsync(project, _files);
            using var unrelated = await WritingJournalGate.EnterAsync(_temp.Combine("other"), _files).WaitAsync(TestWait.Deadline);
            using var stop = new CancellationTokenSource();
            var waiting = WritingJournalGate.EnterAsync(Path.Combine(link, "book"), _files, stop.Token);
            Assert.False(waiting.IsCompleted);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task BackupWaitsForAnActiveCommitBeforeReadingProjectFiles()
    {
        var first = Path.Combine(_root, "first.html");
        var second = Path.Combine(_root, "second.html");
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = new WritingOperationJournal(_root, new PausedCommitFiles(first, paused, resume.Task));
        var operation = await journal.PrepareAsync("update", "fingerprint",
            [new(first, null, "new first"), new(second, null, "new second")]);

        var commit = journal.CommitAsync(operation);
        await paused.Task.WaitAsync(TestWait.Deadline);
        Task<BackupInfo?> backup;
        try
        {
            backup = _backups.CreateAsync("manual");
            Assert.False(backup.IsCompleted);
            Assert.False(Directory.Exists(_temp.Combine("backups")));
        }
        finally { resume.TrySetResult(); }
        await commit.WaitAsync(TestWait.Deadline);

        using var zip = ZipFile.OpenRead(Assert.IsType<BackupInfo>(await backup.WaitAsync(TestWait.Deadline)).Path);
        Assert.Equal(["first.html", "second.html"], zip.Entries.Select(entry => entry.FullName).Order().ToArray());
    }

    private sealed class PausedCommitFiles(string first, TaskCompletionSource paused, Task resume) : FileService, IFileService
    {
        async Task IFileService.WriteTextAsync(string path, string content)
        {
            await WriteTextAsync(path, content);
            if (path == first)
            {
                paused.TrySetResult();
                await resume.WaitAsync(TestWait.Deadline);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackupOfPreparedOperationRestoresCoherentFiles(bool interrupted)
    {
        var first = Path.Combine(_root, "first.html");
        var second = Path.Combine(_root, "second.html");
        await _files.WriteTextAsync(first, "old first");
        await _files.WriteTextAsync(second, "old second");
        await _files.WriteTextAsync(Path.Combine(_root, ".novalist", "project.json"),
            """{"name":"Book","books":[{"name":"One"}]}""");
        var operation = await _journal.PrepareAsync("update", "fingerprint",
            [new(first, "old first", "new first"), new(second, "old second", "new second")]);
        if (interrupted) await _files.WriteTextAsync(first, "new first");
        foreach (var name in new[] { "writing-operations", "writing-structure", "writing-history" })
        {
            if (name != "writing-operations")
                await _files.WriteTextAsync(Path.Combine(_root, ".novalist", name, "record.json"), "{}");
            await _files.WriteTextAsync(Path.Combine(_root, "research", ".novalist", name, "notes.txt"), "keep");
        }

        var backup = Assert.IsType<BackupInfo>(await _backups.CreateAsync("manual"));
        var restored = _temp.Combine("restored");
        await new ArchiveService().RestoreProjectAsync(backup.Path, restored, false);

        Assert.Equal("old first", await _files.ReadTextAsync(Path.Combine(restored, "first.html")));
        Assert.Equal("old second", await _files.ReadTextAsync(Path.Combine(restored, "second.html")));
        foreach (var name in new[] { "writing-operations", "writing-structure", "writing-history" })
        {
            Assert.False(Directory.Exists(Path.Combine(restored, ".novalist", name)));
            Assert.Equal("keep", await _files.ReadTextAsync(Path.Combine(restored, "research", ".novalist", name, "notes.txt")));
        }
        if (!interrupted)
        {
            await _journal.CommitAsync(operation);
            Assert.Equal("new second", await _files.ReadTextAsync(second));
        }
    }

    [Fact]
    public async Task BackupRefusesToPublishWhenRecoveryFindsAnExternalEdit()
    {
        var scene = Path.Combine(_root, "scene.html");
        await _files.WriteTextAsync(scene, "before");
        await _journal.PrepareAsync("update", "fingerprint", [new(scene, "before", "after")]);
        await _files.WriteTextAsync(scene, "external");

        await Assert.ThrowsAsync<IOException>(() => _backups.CreateAsync("manual"));

        Assert.Equal("external", await _files.ReadTextAsync(scene));
        Assert.Empty(await _backups.ListAsync());
    }

    [Fact]
    public async Task RestoringLegacyBackupAsNewRecoversPreparedManifestBeforeAssigningNewIdentity()
    {
        var project = new ProjectService(_files);
        var original = await project.CreateProjectAsync(_temp.Path, "project", "Book");
        var scene = Path.Combine(_root, "scene.html");
        await _files.WriteTextAsync(scene, "before");
        var manifest = Path.Combine(_root, ".novalist", "project.json");
        var before = await _files.ReadTextAsync(manifest);
        var modified = Assert.IsType<JsonObject>(JsonNode.Parse(before));
        modified["coverImage"] = "interrupted.jpg";
        var after = modified.ToJsonString();
        var id = WritingOperationJournal.OperationId("legacy");
        var operation = new WritingOperation(id, "legacy", "hash", "prepared",
            [new(".novalist/project.json", before, after), new("scene.html", "before", "after")]);
        var record = Path.Combine(_root, ".novalist", "writing-operations", id + ".json");
        await _files.WriteTextAsync(record, JsonSerializer.Serialize(operation));
        await _files.WriteTextAsync(manifest, after);
        var archive = _temp.Combine("legacy.zip");
        ZipFile.CreateFromDirectory(_root, archive);

        var restored = await _backups.RestoreAsNewProjectAsync(archive, _temp.Path, "Restored");

        var metadata = await new ProjectService(_files).LoadProjectAsync(restored);
        Assert.Equal("Restored", metadata.Name);
        Assert.NotEqual(original.Id, metadata.Id);
        Assert.Equal(original.CoverImage, metadata.CoverImage);
        Assert.Equal("before", await _files.ReadTextAsync(Path.Combine(restored, "scene.html")));
        Assert.False(File.Exists(Path.Combine(restored, ".novalist", "writing-operations", id + ".json")));
        Assert.Equal(after, await _files.ReadTextAsync(manifest));
    }
}
