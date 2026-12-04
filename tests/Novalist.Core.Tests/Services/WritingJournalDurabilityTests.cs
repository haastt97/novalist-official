using System.Text;
using System.Text.Json;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class WritingJournalDurabilityTests
{
    [Fact]
    public async Task RestartAtEveryDurableWriteRecoversOneCompleteVersionAndRetryIsSafe()
    {
        using var project = new TempDir();
        var files = new RecordingFiles(project.Path);
        var mutations = new[] { "scene.html", "annotations.json", "words.json" }
            .Select(name => new WritingFileMutation(Path.Combine(project.Path, name), "before", "after")).ToArray();
        foreach (var mutation in mutations) await files.WriteTextAsync(mutation.Path, "before");
        var journal = new WritingOperationJournal(project.Path, files);
        await journal.PrepareAndCommitAsync("transaction", "fingerprint", mutations);
        Assert.Equal(6, files.Images.Count); // prepare, three project writes, receipt, cleanup
        foreach (var image in files.Images)
        {
            using var restarted = new TempDir();
            var disk = new FileService();
            foreach (var (name, content) in image)
                await disk.WriteTextAsync(Path.Combine(restarted.Path, name), content);
            var recovered = new WritingOperationJournal(restarted.Path, disk);
            await recovered.RecoverAsync();
            var committed = image.Keys.Any(path => Path.GetFileName(Path.GetDirectoryName(path)) == "receipts");
            var changes = mutations.Select(change => change with { Path = Path.Combine(restarted.Path, Path.GetFileName(change.Path)) }).ToArray();
            foreach (var change in changes)
                Assert.Equal(committed ? "after" : "before", await disk.ReadTextAsync(change.Path));
            await recovered.PrepareAndCommitAsync("transaction", "fingerprint", changes);
            foreach (var change in changes) Assert.Equal("after", await disk.ReadTextAsync(change.Path));
        }
    }

    [Fact]
    public async Task FailedPrepareLeavesAllOriginalFilesIntact()
    {
        using var project = new TempDir();
        var scene = Path.Combine(project.Path, "scene");
        var files = new QuotaFiles(0);
        await files.WriteTextAsync(scene, "before");
        var journal = new WritingOperationJournal(project.Path, files);
        await Assert.ThrowsAsync<IOException>(() => journal.PrepareAndCommitAsync("txn", "fp", [new(scene, "before", "after")]));
        Assert.Equal("before", await File.ReadAllTextAsync(scene));
    }

    [Fact]
    public async Task RetryingAfterCleanupFailsKeepsCommittedTextAndRemovesPendingPayload()
    {
        using var project = new TempDir();
        var files = new InterruptedCleanup();
        var journal = new WritingOperationJournal(project.Path, files);
        var path = Path.Combine(project.Path, "scene.html");
        var prepared = await journal.PrepareAsync("txn", "fp", [new(path, null, "saved")]);
        await Assert.ThrowsAsync<IOException>(() => journal.CommitAsync(prepared));
        Assert.Equal("saved", await File.ReadAllTextAsync(path));
        await journal.CommitAsync(prepared);
        Assert.Empty(Directory.GetFiles(Path.Combine(project.Path, ".novalist", "writing-operations"), "*.json"));
        Assert.Equal("saved", await File.ReadAllTextAsync(path));
    }

    private sealed class InterruptedCleanup : FileService, IFileService
    {
        private bool _failed;
        Task IFileService.DeleteFileAsync(string path)
        {
            if (_failed) return DeleteFileAsync(path);
            _failed = true;
            throw new IOException("Storage unavailable after committing.");
        }
    }

    [Fact]
    public async Task UpgradeWithLittleFreeSpaceResumesAfterAnInterruptedReceiptWrite()
    {
        using var project = new TempDir();
        var files = new QuotaFiles(2048);
        var directory = Path.Combine(project.Path, ".novalist", "writing-operations");
        var prose = new string('x', 500_000);
        var scene = Path.Combine(project.Path, "scene.html");
        await files.WriteTextAsync(scene, prose);
        var originalBytes = await File.ReadAllBytesAsync(scene);
        for (var index = 0; index < 8; index++)
        {
            var txn = "legacy-" + index;
            var id = WritingOperationJournal.OperationId(txn);
            var legacy = new WritingOperation(id, txn, "fp", "committed", [new("scene.html", prose, prose)]);
            await files.WriteTextAsync(Path.Combine(directory, id + ".json"), JsonSerializer.Serialize(legacy));
        }
        files.FailOnWrite = 4;
        var journal = new WritingOperationJournal(project.Path, files);
        await Assert.ThrowsAsync<IOException>(() => journal.RecoverAsync());
        Assert.Equal(5, Directory.GetFiles(directory, "*.json").Length);
        await new WritingOperationJournal(project.Path, files).RecoverAsync();
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(scene));
        Assert.Empty(Directory.GetFiles(directory, "*.json"));
        Assert.InRange(Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length), 1, 8192);
    }

    private sealed class RecordingFiles(string root) : FileService, IFileService
    {
        public List<Dictionary<string, string>> Images { get; } = [];

        async Task IFileService.WriteTextAsync(string path, string content)
        {
            await WriteTextAsync(path, content);
            Record();
        }

        async Task IFileService.DeleteFileAsync(string path)
        {
            await DeleteFileAsync(path);
            Record();
        }

        private void Record() => Images.Add(Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(root, path), File.ReadAllText));
    }

    [Fact]
    public async Task LegacyProseIsFreedBeforeAProviderCopiesAStructuralInverse()
    {
        using var project = new TempDir();
        var directory = Path.Combine(project.Path, ".novalist", "writing-operations");
        var proseId = WritingOperationJournal.OperationId("prose");
        var proseRecord = Path.Combine(directory, proseId + ".json");
        var files = new CopyingProvider(proseRecord);
        await files.CreateDirectoryAsync(directory);
        var splitId = WritingOperationJournal.OperationId("split");
        var split = new WritingOperation(splitId, "split", "fp", "committed", [new("split.html", "old", "new")])
            { Structure = new WritingStructureContext("book", "draft") };
        await files.WriteTextAsync(Path.Combine(directory, splitId + ".json"), JsonSerializer.Serialize(split));
        var prose = new WritingOperation(proseId, "prose", "fp", "committed", [new("scene.html", "old", "new")]);
        await files.WriteTextAsync(proseRecord, JsonSerializer.Serialize(prose));
        var journal = new WritingOperationJournal(project.Path, files);
        await journal.RecoverAsync();
        Assert.False(await files.ExistsAsync(proseRecord));
        Assert.Equal(split.Files, (await journal.ReadOperationAsync(splitId)).Files);
    }

    private sealed class CopyingProvider(string proseRecord) : InMemoryFileService, IFileService
    {
        async Task IFileService.MoveFileAsync(string source, string destination)
        {
            if (await ExistsAsync(proseRecord)) throw new IOException("No room to copy the inverse.");
            await MoveFileAsync(source, destination);
        }
    }

    private sealed class QuotaFiles(int availableBytes) : FileService, IFileService
    {
        public int FailOnWrite { private get; set; }

        Task IFileService.WriteTextAsync(string path, string content)
        {
            if (Encoding.UTF8.GetByteCount(content) > availableBytes || --FailOnWrite == 0)
                throw new IOException("No space left on the project drive.");
            return WriteTextAsync(path, content);
        }
    }
}
