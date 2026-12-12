using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using System.Diagnostics;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed class WritingStructureRpcTests
{
    [Fact]
    public async Task ReconnectedWindowsKeepUndoUntilTheirOwnHistoryIsDiscarded()
    {
        using var dir = new TempDir();
        using var process = Process.GetCurrentProcess();
        var desktop = new WritingHistoryOwner("profile", process.Id, process.StartTime.ToUniversalTime().Ticks, "0");
        using var workspace = new Workspace(dir.Path) { WritingDesktop = desktop };
        await workspace.Projects.CreateProjectAsync(dir.Path, "Project", "Book");
        var root = workspace.Projects.ProjectRoot!;
        var book = workspace.Projects.ActiveBook!;
        var rpc = new WritingRpc(workspace);
        var request = new StructureRequest("insert", 0, book.Id, book.ActiveDraftId, new InsertChapterCommand("Keep chapter", null, null));
        using (WorkspaceRequestContext.Enter(new("1", 0, null), null))
            Assert.Equal("committed", (await rpc.StructureAsync(request)).Status);

        using var reconnected = new Workspace(dir.Path) { WritingDesktop = desktop };
        await reconnected.OpenProjectAsync(root);
        await reconnected.WritingHistoryCleanup;
        var id = WritingOperationJournal.OperationId("insert");
        var journal = new WritingOperationJournal(root, reconnected.FileService);
        var resumed = new WritingRpc(reconnected);
        using (WorkspaceRequestContext.Enter(new("2", 0, null), null))
            await resumed.ReleaseStructureAsync(root, "insert");
        await reconnected.ReleaseClosedWritingWindowAsync("2");
        Assert.Equal("1", (await journal.ReadOperationAsync(id)).Structure!.Owner!.Window);
        using (WorkspaceRequestContext.Enter(new("1", 0, null), null))
        {
            var otherRoot = Path.Combine(dir.Path, "unopened");
            var other = new WritingOperationJournal(otherRoot, new FileService());
            await other.PrepareAndCommitAsync("insert", "elsewhere", [new(Path.Combine(otherRoot, "scene.html"), null, "other")],
                structure: new(null, new(book.Id, book.ActiveDraftId, desktop with { Window = "1" })));
            await resumed.ReleaseStructureAsync(otherRoot, "insert");
            Assert.Equal("elsewhere", (await other.ReadOperationAsync(id)).Fingerprint);
            Assert.Empty((await resumed.UndoStructureAsync(id, 0)).State!.Chapters);
            Assert.Single((await resumed.RedoStructureAsync(id, 0)).State!.Chapters);
            await reconnected.CloseProjectAsync();
            await resumed.ReleaseStructureAsync(root, "insert");
            await resumed.ReleaseStructureAsync(root, "insert");
        }
        Assert.False(File.Exists(Path.Combine(root, ".novalist", "writing-operations", "structure", id + ".json")));
        Assert.False(File.Exists(Path.Combine(root, ".novalist", "writing-operations", "structure-owners", id + ".json")));
        Assert.False(File.Exists(Path.Combine(root, ".novalist", "writing-history", id + ".json")));
        Assert.False(File.Exists(Path.Combine(root, ".novalist", "writing-structure", id + ".json")));
        Assert.Single((await reconnected.OpenProjectAsync(root)).Chapters);
        await reconnected.WritingHistoryCleanup;
    }

    [Fact]
    public async Task ColdOpenReclaimsOnlyVerifiedDeadOwnersAndClosedWindowReleasesOnlyItsEntries()
    {
        using var dir = new TempDir();
        using var process = Process.GetCurrentProcess();
        var live = new WritingHistoryOwner("profile", process.Id, process.StartTime.ToUniversalTime().Ticks, "1");
        using var workspace = new Workspace(dir.Path) { WritingDesktop = live };
        await workspace.Projects.CreateProjectAsync(dir.Path, "Project", "Book");
        var root = workspace.Projects.ProjectRoot!;
        var journal = new WritingOperationJournal(root, workspace.FileService);
        var expired = live with { StartedUtcTicks = live.StartedUtcTicks - TimeSpan.TicksPerSecond };
        var owners = new (string Key, WritingHistoryOwner? Owner)[] {
            ("closed", live), ("other", live with { Window = "2" }), ("dead", expired),
            ("foreign", expired with { Profile = "other profile" }), ("unclaimed", null), ("unreadable-owner", expired),
            ("interrupted-release", expired)
        };
        foreach (var (key, owner) in owners)
            await journal.PrepareAndCommitAsync(key, key, [new(Path.Combine(root, key + ".html"), null, key)],
                structure: new(null, new("book", "draft", owner)));
        bool Retained(string key) => File.Exists(Path.Combine(root, ".novalist", "writing-operations", "structure",
            WritingOperationJournal.OperationId(key) + ".json"));
        await File.WriteAllTextAsync(Path.Combine(root, ".novalist", "writing-operations", "structure-owners",
            WritingOperationJournal.OperationId("unreadable-owner") + ".json"), "{");
        var interrupted = WritingOperationJournal.OperationId("interrupted-release") + ".json";
        File.Delete(Path.Combine(root, ".novalist", "writing-operations", "structure", interrupted));
        await workspace.OpenProjectAsync(root);
        await workspace.WritingHistoryCleanup;
        Assert.False(Retained("dead"));
        Assert.False(File.Exists(Path.Combine(root, ".novalist", "writing-operations", "structure-owners", interrupted)));
        Assert.True(Retained("closed"));
        var pending = Path.Combine(root, ".novalist", "writing-operations", "pending.json");
        await File.WriteAllTextAsync(pending, "{}");
        await workspace.ReleaseClosedWritingWindowAsync("1");
        Assert.True(Retained("closed"));
        File.Delete(pending);
        await workspace.ReleaseClosedWritingWindowAsync("1");
        Assert.False(Retained("closed"));
        Assert.True(Retained("other"));
        Assert.True(Retained("foreign"));
        Assert.True(Retained("unclaimed"));
        Assert.True(Retained("unreadable-owner"));
        Assert.Equal("closed", await File.ReadAllTextAsync(Path.Combine(root, "closed.html")));
    }

    [Fact]
    public async Task RpcCreatesPreviewsAndRestoresStructureWithExplicitEpoch()
    {
        using var dir = new TempDir();
        using var workspace = new Workspace(dir.Path);
        await workspace.Projects.CreateProjectAsync(dir.Path, "Project", "Book");
        var book = workspace.Projects.ActiveBook!;
        var rpc = new WritingRpc(workspace);
        var request = new StructureRequest("insert", 0, book.Id, book.ActiveDraftId, new InsertChapterCommand("Chapter", null, null));
        Assert.Equal("retryable", (await rpc.StructureAsync(request with { ExpectedEpoch = 1 })).Status);
        Assert.Equal("retryable", (await rpc.StructureAsync(request with { Command = new InsertChapterCommand("", null, null) })).Status);
        var result = await rpc.StructureAsync(request);
        Assert.Equal("committed", result.Status);
        Assert.NotNull(result.FocusScene);
        Assert.Single(result.State!.Chapters);
        var move = new MoveScenesCommand([result.FocusScene.SceneId], result.FocusScene.ChapterGuid, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rpc.PreviewMoveAsync(book.Id, book.ActiveDraftId, 1, move));
        Assert.Empty((await rpc.PreviewMoveAsync(book.Id, book.ActiveDraftId, 0, move)).Changes);
        var stale = await rpc.StructureAsync(request with { TransactionId = "stale", Command = move with { PreviewToken = "invalid" } });
        Assert.Equal("stale-move-preview", stale.ErrorCode);
        Assert.NotEmpty(rpc.PreviewRegroup(book.Id, book.ActiveDraftId, 0).RevisionToken);
        Assert.Throws<InvalidOperationException>(() => rpc.PreviewRegroup(book.Id, "wrong", 0));
        Assert.Empty((await rpc.UndoStructureAsync(result.OperationId!, 0)).State!.Chapters);
        Assert.Single((await rpc.RedoStructureAsync(result.OperationId!, 0)).State!.Chapters);
        var scene = result.FocusScene!;
        var split = new SplitSceneCommand(scene, "", "New", "Old", ContentHasher.Hash("Old"));
        Assert.Equal("conflict", (await rpc.StructureAsync(request with { TransactionId = "split", Command = split })).Status);
    }
}
