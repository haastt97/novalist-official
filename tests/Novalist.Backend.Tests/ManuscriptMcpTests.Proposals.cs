using System.Text.Json;
using ModelContextProtocol.Protocol;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Services;
using Novalist.Extensions.Mcp;
using Novalist.Sdk.Automation;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed partial class ManuscriptMcpTests
{
    [Theory]
    [InlineData("Ada left.", "Ada crossed the harbour.")]
    [InlineData("Then Ada", "Afterwards she")]
    [InlineData("Ada", "")]
    [InlineData("da", "lice")]
    public async Task LinkedNamesAreReadableButOnlySurroundingProseCanBeEdited(string original, string replacement)
    {
        await using var host = CreateHost();
        using var rpc = AttachTo(host);
        await rpc.InvokeAsync<object>("project/create", _temp.Path, "Novel", "Book");
        var projects = host.Workspace.Projects;
        var chapter = await projects.CreateChapterAsync("Harbour");
        var scene = await projects.CreateSceneAsync(chapter.Guid, "Leaving");
        const string link = """<span class="nv-entity-mention" data-entity-id="ada">Ada</span>""";
        const string html = $"<p>Then {link} left.</p>";
        await host.Workspace.WriteSceneAsync(chapter.Guid, scene.Id, html, "Then Ada left.");
        using var session = host.Workspace.Automation!.OpenSession();
        var ct = CancellationToken.None;
        var page = await session.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        Assert.Equal("Then Ada left.", page.Text);
        var unsafeEdit = new SceneEditProposal(chapter.Guid, scene.Id, page.SceneRevision!, original, replacement, "Revise.");
        var safeEdit = unsafeEdit with { OriginalText = " left.", ReplacementText = " returned." };
        session.ProposalsEnabled = true;
        var error = await Assert.ThrowsAsync<AutomationException>(() => session.ProposeSceneEditsAsync([unsafeEdit], ct));
        Assert.Contains("linked", error.Message);
        Assert.Empty(await rpc.InvokeAsync<PendingProposal[]>("proposals/inbox"));
        session.WriteEnabled = true;
        await Assert.ThrowsAsync<AutomationException>(() => session.ReplaceSceneTextAsync(
            chapter.Guid, scene.Id, page.SceneRevision!, original, replacement, ct));
        Assert.Equal(html, await projects.ReadSceneContentAsync(chapter, scene));
        Assert.Empty(await new SnapshotService(projects, host.Workspace.FileService).ListAsync(scene));

        session.ProposalsEnabled = true;
        await session.ProposeSceneEditsAsync([safeEdit], ct);
        var row = Assert.Single(await rpc.InvokeAsync<PendingProposal[]>("proposals/inbox"));
        Assert.Equal("ok", await rpc.InvokeAsync<string>("proposals/decide", row.Id, "accept", null));
        Assert.Equal($"<p>Then {link} returned.</p>", await projects.ReadSceneContentAsync(chapter, scene));
        Assert.Equal(1, await projects.SyncMentionDisplayTextAsync("ada", "Alice"));
        Assert.Equal($"<p>Then {link.Replace("Ada", "Alice")} returned.</p>", await projects.ReadSceneContentAsync(chapter, scene));
    }

    [Fact]
    public async Task ProposalsAreAtomicReadOnlyUntilReviewedAndCannotGrantDirectEdits()
    {
        await using var host = CreateHost();
        using var rpc = AttachTo(host);
        await rpc.InvokeAsync<object>("project/create", _temp.Path, "Novel", "Book");
        var projects = host.Workspace.Projects;
        var chapter = await projects.CreateChapterAsync("Harbour");
        var scene = await projects.CreateSceneAsync(chapter.Guid, "Arrival");
        var later = await projects.CreateSceneAsync(chapter.Guid, "Departure");
        const string html = "<p>Her <em>blue</em> boat drifted.</p>";
        await host.Workspace.WriteSceneAsync(chapter.Guid, scene.Id, html, "Her blue boat drifted.");
        await host.Workspace.WriteSceneAsync(chapter.Guid, later.Id, "<p>Cold wind.</p>", "Cold wind.");
        var snapshots = new SnapshotService(projects, host.Workspace.FileService);
        await InstallExtensionAsync(rpc);
        var started = await PanelAsync(rpc, "start");
        var connection = Assert.IsType<ManuscriptMcpConnection>(started.Connection);
        using var deadline = new CancellationTokenSource(TestWait.Deadline);
        var ct = deadline.Token;
        await using var client = await ConnectAsync(connection, "2025-11-25", ct);

        async Task<SceneEditProposal> ProposalAsync(string id, string original, string replacement)
        {
            var read = await client.CallToolAsync("read_scene", new Dictionary<string, object?>
                { ["chapterId"] = chapter.Guid, ["sceneId"] = id }, cancellationToken: ct);
            var revision = Assert.IsType<JsonElement>(read.StructuredContent).GetProperty("sceneRevision").GetString()!;
            return new SceneEditProposal(chapter.Guid, id, revision, original, replacement, "Check the weather.");
        }

        ValueTask<CallToolResult> SubmitAsync(params SceneEditProposal[] edits)
            => client.CallToolAsync("propose_scene_edits", new Dictionary<string, object?> { ["edits"] = edits }, cancellationToken: ct);
        Task<PendingProposal[]> InboxAsync() => rpc.InvokeAsync<PendingProposal[]>("proposals/inbox");
        Task<string> DecideAsync(PendingProposal row, string action = "accept", string? text = null)
            => rpc.InvokeAsync<string>("proposals/decide", row.Id, action, text);
        async Task<string[]> ToolsAsync() => (await client.ListToolsAsync(cancellationToken: ct)).Select(t => t.Name).ToArray();

        var paint = await ProposalAsync(scene.Id, "blue", "scarlet");
        var motion = paint with { OriginalText = "drifted", ReplacementText = "sailed" };
        var wind = await ProposalAsync(later.Id, "Cold", "Warm");
        Assert.DoesNotContain("propose_scene_edits", await ToolsAsync());
        Assert.True((await SubmitAsync(paint)).IsError);
        Assert.NotNull((await PanelAsync(rpc, "sceneProposals", "wrong", true)).Error);
        Assert.True((await PanelAsync(rpc, "sceneEdits", connection.Url, true)).Status.WriteEnabled);
        Assert.True((await SubmitAsync(paint)).IsError);
        var grant = (await PanelAsync(rpc, "sceneProposals", connection.Url, true)).Status;
        Assert.True(grant.ProposalsEnabled);
        Assert.False(grant.WriteEnabled);
        var tools = await ToolsAsync();
        Assert.Contains("propose_scene_edits", tools);
        Assert.DoesNotContain("replace_scene_text", tools);
        Assert.DoesNotContain(tools, name => name.Contains("accept") || name.Contains("decide"));
        var direct = new Dictionary<string, object?>
        {
            ["chapterId"] = chapter.Guid, ["sceneId"] = scene.Id, ["sceneRevision"] = paint.SceneRevision,
            ["originalText"] = "blue", ["replacementText"] = "red"
        };
        Assert.True((await client.CallToolAsync("replace_scene_text", direct, cancellationToken: ct)).IsError);
        Assert.True((await SubmitAsync()).IsError);
        Assert.True((await SubmitAsync(Enumerable.Repeat(paint, 21).ToArray())).IsError);
        Assert.True((await SubmitAsync(paint with { ReplacementText = new string('x', 4001) })).IsError);
        Assert.True((await SubmitAsync(paint with { Reason = new string('x', 501) })).IsError);
        host.Workspace.Editing.Set(chapter.Guid, later.Id, true);
        Assert.True((await SubmitAsync(paint, wind)).IsError);
        host.Workspace.Editing.Set(chapter.Guid, later.Id, false);
        Assert.True((await SubmitAsync(paint, wind with { SceneRevision = "stale" })).IsError);
        Assert.True((await SubmitAsync(paint, paint with { OriginalText = "blue boat" })).IsError);
        Assert.True((await SubmitAsync(paint with { OriginalText = "e" })).IsError);
        Assert.True((await SubmitAsync(paint with { Reason = " " })).IsError);
        later.Inactive = true;
        Assert.True((await SubmitAsync(paint, wind)).IsError);
        later.Inactive = false;
        Assert.Empty(await InboxAsync());

        var submitted = await SubmitAsync(paint, motion, wind);
        Assert.False(submitted.IsError ?? false, (submitted.Content.FirstOrDefault() as TextContentBlock)?.Text);
        Assert.True((await SubmitAsync(paint)).IsError);
        Assert.Equal(html, await projects.ReadSceneContentAsync(chapter, scene));
        Assert.Equal(4, scene.WordCount);
        Assert.Empty(await snapshots.ListAsync(scene));
        Assert.Empty(await new SuggestionsRpc(host.Workspace).InboxAsync());
        Assert.False((await PanelAsync(rpc, "sceneProposals", connection.Url, false)).Status.ProposalsEnabled);
        Assert.True((await SubmitAsync(wind with { ReplacementText = "Wild" })).IsError);
        await PanelAsync(rpc, "stop");
        var rows = await InboxAsync();
        Assert.Equal(3, rows.Length);
        Assert.Single(rows.Select(row => row.BatchId).Distinct());
        Assert.Equal(paint, rows[0].Edit);

        host.Workspace.Editing.Set(chapter.Guid, scene.Id, true);
        Assert.Equal("unsaved", await DecideAsync(rows[0]));
        host.Workspace.Editing.Set(chapter.Guid, scene.Id, false);
        scene.ExcludeFromExport = true;
        Assert.Equal("unavailable", await DecideAsync(rows[0]));
        scene.ExcludeFromExport = false;
        Assert.Equal("invalid", await DecideAsync(rows[0], text: "multiple\nlines"));
        Assert.Empty(await snapshots.ListAsync(scene));
        Assert.Equal("ok", await DecideAsync(rows[0], text: "<green>"));
        Assert.Equal("missing", await DecideAsync(rows[0]));
        Assert.Equal("ok", await DecideAsync(rows[1]));
        Assert.Equal("<p>Her <em>&lt;green&gt;</em> boat sailed.</p>", await projects.ReadSceneContentAsync(chapter, scene));
        Assert.Contains(await snapshots.ListAsync(scene), entry => entry.Content == html);
        await host.Workspace.WriteSceneAsync(chapter.Guid, later.Id, "<p>Cold sea wind.</p>", "Cold sea wind.");
        Assert.Equal("stale", await DecideAsync(rows[2]));
        Assert.Equal(rows[2].Id, Assert.Single(await InboxAsync()).Id);
        Assert.Equal("ok", await DecideAsync(rows[2], "reject"));
        Assert.Equal("<p>Cold sea wind.</p>", await projects.ReadSceneContentAsync(chapter, later));
        Assert.Empty(await snapshots.ListAsync(later));
        Assert.Empty(await InboxAsync());
    }

    [Fact]
    public async Task PendingProposalsCannotFollowASwitchAwayAndBackToTheSameDraft()
    {
        await using var host = CreateHost();
        using var rpc = AttachTo(host);
        await rpc.InvokeAsync<object>("project/create", _temp.Path, "Novel", "Book");
        var projects = host.Workspace.Projects;
        var original = projects.ActiveBook!.ActiveDraftId;
        var draft = await projects.CreateDraftAsync("Second");
        var chapter = await projects.CreateChapterAsync("Opening");
        var scene = await projects.CreateSceneAsync(chapter.Guid, "Blank");
        using var session = host.Workspace.Automation!.OpenSession();
        session.ProposalsEnabled = true;
        var page = await session.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, CancellationToken.None);
        await session.ProposeSceneEditsAsync([new(chapter.Guid, scene.Id, page.SceneRevision!, "", "Opening.", "Start here.")], CancellationToken.None);
        var pending = Assert.Single(await rpc.InvokeAsync<PendingProposal[]>("proposals/inbox"));
        for (var i = 1; i < 100; i++)
            await session.ProposeSceneEditsAsync([pending.Edit with { ReplacementText = $"Opening {i}." }], CancellationToken.None);
        var full = await Assert.ThrowsAsync<AutomationException>(() => session.ProposeSceneEditsAsync(
            [pending.Edit with { ReplacementText = "Overflow." }], CancellationToken.None));
        Assert.Contains("100 pending proposals", full.Message);
        Assert.Equal(100, (await rpc.InvokeAsync<PendingProposal[]>("proposals/inbox")).Length);
        await rpc.InvokeAsync<object>("project/switchDraft", draft.Id);
        await rpc.InvokeAsync<object>("project/switchDraft", original);
        Assert.Empty(await rpc.InvokeAsync<PendingProposal[]>("proposals/inbox"));
        Assert.Equal("missing", await rpc.InvokeAsync<string>("proposals/decide", pending.Id, "accept", null));
        Assert.DoesNotContain("Opening.", await projects.ReadSceneContentAsync(chapter, scene));
    }
}
