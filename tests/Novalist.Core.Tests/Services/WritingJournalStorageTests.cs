using System.Text.Json;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class WritingJournalStorageTests
{
    [Fact]
    public async Task TenThousandGrowingSavesKeepOneSmallReceiptAndReadNoCompletedHistoryDuringRecovery()
    {
        using var project = new TempDir();
        var files = new CountingFiles();
        var scene = Path.Combine(project.Path, "scene.html");
        var journal = new WritingOperationJournal(project.Path, files);
        var stream = Guid.NewGuid();
        string? before = null;
        for (var index = 1; index <= 10_000; index++)
        {
            var after = before + "x";
            await journal.PrepareAndCommitAsync($"writing-v1:{stream:D}:{index}", index.ToString(), [new(scene, before, after)]);
            before = after;
        }
        var receipt = Assert.Single(files.Files, entry => entry.Key != scene);
        Assert.True(receipt.Value.Length < 1024);
        Assert.DoesNotContain(new string('x', 16), receipt.Value);
        Assert.Equal(before, files.Files[scene]);
        files.Reads = 0;
        await new WritingOperationJournal(project.Path, files).RecoverAsync();
        Assert.Equal(0, files.Reads);
    }

    private sealed class CountingFiles : InMemoryFileService, IFileService
    {
        internal int Reads { get; set; }
        Task<string> IFileService.ReadTextAsync(string path)
        {
            Reads++;
            return ReadTextAsync(path);
        }
    }

    [Fact]
    public async Task CommittedSaveRetainsRetryResultWithoutProse()
    {
        using var project = new TempDir();
        var files = new FileService();
        var scene = Path.Combine(project.Path, "scene.html");
        var journal = new WritingOperationJournal(project.Path, files);
        const string prose = "unique manuscript passage";
        var change = await journal.PrepareAsync("txn", "fp", [new(scene, null, prose)]);
        await journal.CommitAsync(change);
        await new WritingOperationJournal(project.Path, files).RecoverAsync();
        Assert.Equal("committed", (await journal.FindAsync("txn", "fp"))?.State);
        foreach (var path in Directory.GetFiles(Path.Combine(project.Path, ".novalist"), "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(prose, await File.ReadAllTextAsync(path));
        Assert.Equal(prose, await File.ReadAllTextAsync(scene));
    }

    [Fact]
    public async Task OpensLegacyCommittedAndPartiallyAppliedRecordsWithoutLosingManuscriptOrRetry()
    {
        using var project = new TempDir();
        var files = new FileService();
        var directory = Path.Combine(project.Path, ".novalist", "writing-operations");
        var journal = new WritingOperationJournal(project.Path, files);
        const string prose = "old v3.8.1 manuscript passage";
        await files.WriteTextAsync(Path.Combine(project.Path, "scene.html"), prose);
        foreach (var (transaction, state, before) in new[] { ("complete", "committed", "initial"), ("incomplete", "prepared", prose) })
        {
            var id = WritingOperationJournal.OperationId(transaction);
            var after = state == "prepared" ? "half-written" : prose;
            var operation = new WritingOperation(id, transaction, "fp", state, [new("scene.html", before, after)]);
            await files.WriteTextAsync(Path.Combine(directory, id + ".json"), JsonSerializer.Serialize(operation));
        }
        await files.WriteTextAsync(Path.Combine(project.Path, "scene.html"), "half-written");
        await journal.RecoverAsync();
        await journal.RecoverAsync();
        Assert.Equal(prose, await files.ReadTextAsync(Path.Combine(project.Path, "scene.html")));
        Assert.Equal("committed", (await journal.FindAsync("complete", "fp"))?.State);
        foreach (var path in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(prose, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task UnreadableLegacyRecordIsReportedAndOtherCompletedRecordsStillReleaseSpace()
    {
        using var project = new TempDir();
        var files = new InMemoryFileService();
        var directory = Path.Combine(project.Path, ".novalist", "writing-operations");
        await files.CreateDirectoryAsync(directory);
        var broken = Path.Combine(directory, WritingOperationJournal.OperationId("broken") + ".json");
        await files.WriteTextAsync(broken, "{incomplete");
        var id = WritingOperationJournal.OperationId("saved");
        var path = Path.Combine(directory, id + ".json");
        var completed = new WritingOperation(id, "saved", "fp", "committed", [new("scene.html", "before", "after")]);
        await files.WriteTextAsync(path, JsonSerializer.Serialize(completed));
        var journal = new WritingOperationJournal(project.Path, files);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => journal.RecoverAsync());
        Assert.Contains(broken, failure.Message);
        Assert.Equal("{incomplete", await files.ReadTextAsync(broken));
        Assert.False(await files.ExistsAsync(path));
        Assert.Equal("committed", (await journal.FindAsync("saved", "fp"))?.State);
    }
}
