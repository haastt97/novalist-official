using System.Text.Json;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class WritingOperationReceiptTests
{
    [Theory]
    [InlineData("legacy-id")]
    [InlineData("writing-v1:87c012ea-b201-4e31-b69c-a5155db46aef:11")]
    public async Task RollbackKeepsFingerprintAcrossRestartAndMatchingRetryCanCommit(string id)
    {
        using var directory = new TempDir();
        var files = new FileService();
        var journal = new WritingOperationJournal(directory.Path, files);
        var path = Path.Combine(directory.Path, "scene.html");
        WritingFileMutation[] changes = [new(path, null, "saved")];
        await journal.RollbackAsync(await journal.PrepareAsync(id, "original", changes));
        var reopened = new WritingOperationJournal(directory.Path, files);
        await reopened.RecoverAsync();
        var rollback = await reopened.FindAsync(id, "original");
        Assert.NotNull(rollback);
        Assert.Equal("rolledBack", rollback.State);
        Assert.Empty(rollback.Files);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.PrepareAsync(id, "changed", [new(path, null, "other")]));
        await reopened.PrepareAsync(id, "original", changes);
        await files.WriteTextAsync(path, "saved");
        await reopened.RecoverAsync();
        Assert.False(await files.ExistsAsync(path));
        await reopened.CommitAsync(await reopened.PrepareAsync(id, "original", changes));
        var committed = await reopened.FindAsync(id, "original");
        Assert.NotNull(committed);
        Assert.Equal("committed", committed.State);
        Assert.Equal("saved", await files.ReadTextAsync(path));
    }

    [Theory]
    [InlineData("writing-v1:87c012ea-b201-4e31-b69c-a5155db46aef:{0}")]
    [InlineData("shared-metadata:{0}:87c012ea-b201-4e31-b69c-a5155db46aef")]
    [InlineData("structure-history:7777777777777777777777777777777777777777777777777777777777777777:{0}")]
    public async Task EarlierSequenceCannotReplayWhenItsOriginalBeforeImageReturns(string pattern)
    {
        using var directory = new TempDir();
        var files = new FileService();
        var journal = new WritingOperationJournal(directory.Path, files);
        var path = Path.Combine(directory.Path, "scene.html");
        var firstId = string.Format(pattern, 1);
        var nextId = string.Format(pattern, 2);
        await journal.CommitAsync(await journal.PrepareAsync(firstId, "first", [new(path, null, "content")]));
        var focus = new SceneRef("book", "draft", "chapter", "scene");
        WritingSceneHash[] hashes = [new(focus, "saved")];
        await journal.CommitAsync(await journal.PrepareAsync(nextId, "second", [new(path, "content", null)], hashes: hashes));
        var restarted = new WritingOperationJournal(directory.Path, files);
        await restarted.RecoverAsync();
        Assert.False(await files.ExistsAsync(path));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.PrepareAsync(firstId, "first", [new(path, null, "content")]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.FindAsync(firstId, "different"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.FindAsync(nextId, "different"));
        var retry = await restarted.FindAsync(nextId, "second");
        Assert.NotNull(retry);
        Assert.Equal(hashes, retry.Hashes);
        Assert.Empty(retry.Files);
        var receipts = Path.Combine(directory.Path, ".novalist", "writing-operations", "receipts");
        Assert.Single(await files.GetFilesAsync(receipts));
    }

    [Fact]
    public async Task MigratingAnOlderLegacyRecordPreservesNewerResult()
    {
        using var directory = new TempDir();
        var files = new FileService();
        var journal = new WritingOperationJournal(directory.Path, files);
        var ops = Path.Combine(directory.Path, ".novalist", "writing-operations");
        const string latest = "shared-metadata:34:409620a7-328d-44cd-b9e3-e130323beb68";
        const string earlier = "shared-metadata:31:409620a7-328d-44cd-b9e3-e130323beb68";
        await journal.CommitAsync(await journal.PrepareAsync(latest, "latest", [new(Path.Combine(directory.Path, "meta.json"), null, "latest")]));
        var id = WritingOperationJournal.OperationId(earlier);
        var legacy = new WritingOperation(id, earlier, "earlier", "committed", [new("meta.json", null, "earlier")]);
        await files.WriteTextAsync(Path.Combine(ops, id + ".json"), JsonSerializer.Serialize(legacy));
        await journal.RecoverAsync();
        Assert.NotNull(await journal.FindAsync(latest, "latest"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => journal.FindAsync(earlier, "earlier"));
        Assert.Equal("latest", await files.ReadTextAsync(Path.Combine(directory.Path, "meta.json")));
        Assert.Empty(await files.GetFilesAsync(ops, "*.json"));
    }
}
