using System.Text.Json;
using System.Text.Json.Nodes;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class WritingJournalRecoveryRecordTests : IDisposable
{
    private readonly TempDir _project = new();
    private readonly InMemoryFileService _files = new();
    private readonly WritingOperationJournal _journal;

    public WritingJournalRecoveryRecordTests() => _journal = new(_project.Path, _files);

    public void Dispose() => _project.Dispose();

    private string Records => _project.Combine(".novalist", "writing-operations");

    [Fact]
    public async Task CommitRequiresADurablePreparationWithTheSameFingerprint()
    {
        var prepared = await _journal.PrepareAsync("txn", "fp", [new(_project.Combine("scene"), null, "saved")]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _journal.CommitAsync(prepared with { Fingerprint = "different" }));
        await _files.DeleteFileAsync(Path.Combine(Records, prepared.OperationId + ".json"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _journal.CommitAsync(prepared));
        Assert.False(await _files.ExistsAsync(_project.Combine("scene")));
    }

    [Fact]
    public async Task JournalRejectsMalformedStructureIdentifiersAndMisfiledReceipts()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => _journal.ReadOperationAsync(new string('z', 64)));
        const string txn = "extension:session:1";
        await _journal.PrepareAndCommitAsync(txn, "fp", [new(_project.Combine("scene"), null, "saved")]);
        var receipt = Path.Combine(Records, "receipts", "single-" + WritingOperationJournal.OperationId(txn) + ".json");
        var content = JsonNode.Parse(await _files.ReadTextAsync(receipt))!.AsObject();
        content["TransactionId"] = "different";
        await _files.WriteTextAsync(receipt, content.ToJsonString());

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => _journal.FindAsync(txn, "fp"));
        Assert.Contains(receipt, error.Message);
        Assert.Equal("saved", await _files.ReadTextAsync(_project.Combine("scene")));
    }

    [Fact]
    public async Task MigratingALegacyRollbackRetainsOnlyItsRetryReceipt()
    {
        await _files.CreateDirectoryAsync(Records);
        var id = WritingOperationJournal.OperationId("txn");
        var legacy = new WritingOperation(id, "txn", "fp", "rolledBack", [new("scene", null, "attempted")]);
        var path = Path.Combine(Records, id + ".json");
        await _files.WriteTextAsync(path, JsonSerializer.Serialize(legacy));
        await _journal.RecoverAsync();
        Assert.False(await _files.ExistsAsync(path));
        var receipt = Assert.IsType<WritingOperation>(await _journal.FindAsync("txn", "fp"));
        Assert.Equal("rolledBack", receipt.State);
        Assert.Empty(receipt.Files);
        Assert.False(await _files.ExistsAsync(_project.Combine("scene")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoveryDropsADuplicateInverseOnlyWhenBothRecordsMatch(bool matching)
    {
        var operation = await _journal.PrepareAndCommitAsync("split", "fp", [new(_project.Combine("scene"), null, "split")],
            structure: new(null, new WritingStructureContext("book", "draft")));
        var pending = Path.Combine(Records, operation.OperationId + ".json");
        var inverse = Path.Combine(Records, "structure", operation.OperationId + ".json");
        var original = await _files.ReadTextAsync(inverse);
        await _files.WriteTextAsync(pending, original);
        if (matching)
        {
            await _journal.RecoverAsync();
            Assert.False(await _files.ExistsAsync(pending));
        }
        else
        {
            await _files.WriteTextAsync(inverse, "unrelated undo");
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => _journal.RecoverAsync());
            Assert.Contains(inverse, error.Message);
            Assert.Equal(original, await _files.ReadTextAsync(pending));
        }
        Assert.Equal(matching ? original : "unrelated undo", await _files.ReadTextAsync(inverse));
        Assert.Equal("split", await _files.ReadTextAsync(_project.Combine("scene")));
    }

    [Fact]
    public void PhysicalPathsRejectSiblingsOutsideTheRoot()
    {
        var root = _project.Combine("book");
        var sibling = _project.Combine("book copy", "notes");
        Assert.Throws<InvalidDataException>(() => WritingOperationJournal.RequirePhysicalPath(root, sibling));
    }

    [Fact]
    public async Task PhysicalJournalRejectsAMutationThroughALink()
    {
        var target = _project.Combine("scene");
        File.WriteAllText(target, "before");
        var link = _project.Combine("alias");
        File.CreateSymbolicLink(link, target);
        var journal = new WritingOperationJournal(_project.Path, new FileService());
        await Assert.ThrowsAsync<InvalidDataException>(() => journal.PrepareAndCommitAsync("txn", "fp", [new(link, "before", "after")]));
        Assert.Equal("before", File.ReadAllText(target));
        Assert.False(Directory.Exists(Records));
    }
}
