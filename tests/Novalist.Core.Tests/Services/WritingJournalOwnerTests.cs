using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class WritingJournalOwnerTests : IDisposable
{
    private readonly TempDir _project = new();
    private readonly InMemoryFileService _files = new();
    private readonly WritingOperationJournal _journal;
    private readonly WritingHistoryOwner _owner;

    public WritingJournalOwnerTests()
    {
        _journal = new(_project.Path, _files);
        using var process = Process.GetCurrentProcess();
        _owner = new("desktop", process.Id, process.StartTime.ToUniversalTime().Ticks, "window");
    }

    public void Dispose() => _project.Dispose();

    private string OwnerPath(string id) => _project.Combine(".novalist", "writing-operations", "structure-owners", id + ".json");
    private string InversePath(string id) => _project.Combine(".novalist", "writing-operations", "structure", id + ".json");

    private async Task<string> CommitStructureAsync(string transaction, WritingHistoryOwner owner)
    {
        var operation = await _journal.PrepareAndCommitAsync(transaction, "fp",
            [new(_project.Combine(transaction + ".html"), null, "split")],
            structure: new(null, new("book", "draft", owner)));
        return operation.OperationId;
    }

    [Fact]
    public async Task ClosingOneWindowReleasesItsHistoryAndKeepsTheOtherWindowAndOriginalCommitReceipt()
    {
        var mine = await CommitStructureAsync("mine", _owner);
        var theirs = await CommitStructureAsync("theirs", _owner with { Window = "other" });
        var history = _project.Combine(".novalist", "writing-history", mine + ".json");
        var marker = _project.Combine(".novalist", "writing-structure", mine + ".json");
        var transaction = $"structure-history:{mine}:1";
        await _journal.PrepareAndCommitAsync(transaction, "undo", [new(history, null, "undo"), new(marker, null, "marker")]);
        Assert.Equal(_owner, JsonSerializer.Deserialize<WritingHistoryOwner>(await _files.ReadTextAsync(OwnerPath(mine))));

        await _journal.ReleaseAbandonedStructuresAsync(_owner);
        Assert.True(await _files.ExistsAsync(InversePath(mine)));
        await _journal.ReleaseAbandonedStructuresAsync(_owner, windowClosed: true);

        foreach (var removed in new[] { InversePath(mine), OwnerPath(mine), history, marker })
            Assert.False(await _files.ExistsAsync(removed));
        Assert.Null(await _journal.FindAsync(transaction, "undo"));
        Assert.Equal("committed", (await _journal.FindAsync("mine", "fp"))?.State);
        Assert.True(await _files.ExistsAsync(InversePath(theirs)));
        Assert.True(await _files.ExistsAsync(OwnerPath(theirs)));
    }

    [Fact]
    public async Task CleanupReleasesOnlyConfirmedAbandonedOwnersInTheSameProfile()
    {
        var reused = await CommitStructureAsync("reused", _owner with { StartedUtcTicks = _owner.StartedUtcTicks - 1 });
        var exited = await CommitStructureAsync("exited", _owner with { ProcessId = int.MaxValue });
        var unknown = await CommitStructureAsync("unknown", _owner with { StartedUtcTicks = 0 });
        var foreign = await CommitStructureAsync("foreign", _owner with { Profile = "other", ProcessId = int.MaxValue });

        await _journal.ReleaseAbandonedStructuresAsync(_owner);

        Assert.False(await _files.ExistsAsync(InversePath(reused)));
        Assert.False(await _files.ExistsAsync(InversePath(exited)));
        Assert.True(await _files.ExistsAsync(InversePath(unknown)));
        Assert.True(await _files.ExistsAsync(InversePath(foreign)));
    }

    [Fact]
    public async Task InaccessibleProcessKeepsItsHistoryForALaterCleanup()
    {
        var id = await CommitStructureAsync("owned", _owner);
        await _journal.ReleaseAbandonedStructuresAsync(_owner, false, _ => throw new Win32Exception(5));
        Assert.True(await _files.ExistsAsync(InversePath(id)));
        Assert.True(await _files.ExistsAsync(OwnerPath(id)));
    }

    [Fact]
    public async Task PendingTransactionDelaysReleaseAndOnlyRecordedOwnerCanFinishIt()
    {
        var id = await CommitStructureAsync("owned", _owner);
        var pending = await _journal.PrepareAsync("pending", "fp", [new(_project.Combine("next"), null, "text")]);
        await Assert.ThrowsAsync<IOException>(() => _journal.ReleaseStructureAsync(id, _owner));
        await _journal.RollbackAsync(pending);
        await _journal.ReleaseStructureAsync(id, _owner with { Window = "other" });
        Assert.True(await _files.ExistsAsync(InversePath(id)));

        await _files.DeleteFileAsync(InversePath(id));
        await _journal.ReleaseStructureAsync(id, _owner with { Window = "other" });
        Assert.True(await _files.ExistsAsync(OwnerPath(id)));
        await _journal.ReleaseStructureAsync(id, _owner);
        Assert.False(await _files.ExistsAsync(OwnerPath(id)));
    }

    [Fact]
    public async Task MalformedAndConcurrentlyRemovedOwnerRecordsLeaveInversesIntact()
    {
        var invalid = await CommitStructureAsync("invalid", _owner);
        await _files.WriteTextAsync(OwnerPath(invalid), "{");
        await _journal.ReleaseAbandonedStructuresAsync(_owner, windowClosed: true);
        Assert.True(await _files.ExistsAsync(InversePath(invalid)));
        Assert.Equal("{", await _files.ReadTextAsync(OwnerPath(invalid)));

        var removed = new DisappearingOwnerFiles();
        var journal = new WritingOperationJournal(_project.Path, removed);
        var operation = await journal.PrepareAndCommitAsync("removed", "fp", [new(_project.Combine("scene"), null, "text")],
            structure: new(null, new("book", "draft", _owner)));
        removed.VanishingPath = OwnerPath(operation.OperationId);
        await journal.ReleaseAbandonedStructuresAsync(_owner, windowClosed: true);
        Assert.True(await removed.ExistsAsync(InversePath(operation.OperationId)));
        Assert.False(await removed.ExistsAsync(OwnerPath(operation.OperationId)));
    }

    private sealed class DisappearingOwnerFiles : InMemoryFileService, IFileService
    {
        internal string? VanishingPath { get; set; }

        async Task<string> IFileService.ReadTextAsync(string path)
        {
            if (path == VanishingPath) await DeleteFileAsync(path);
            return await ReadTextAsync(path);
        }
    }
}
