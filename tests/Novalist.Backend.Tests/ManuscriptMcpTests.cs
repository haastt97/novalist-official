using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Nerdbank.Streams;
using Novalist.Backend.Extensions;
using Novalist.Extensions.Mcp;
using Novalist.Sdk.Automation;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using StreamJsonRpc;
using Xunit;

namespace Novalist.Backend.Tests;

[Collection("BackendStatics")]
public sealed partial class ManuscriptMcpTests : IDisposable
{
    private readonly TempDir _temp = new();
    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task McpClientsDiscoverReadOnlyToolsAndReadOnlyEligibleSavedContent(string protocolVersion)
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        await workspace.Projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        var chapter = await workspace.Projects.CreateChapterAsync("First chapter");
        await workspace.Projects.CreateChapterAsync("Second chapter");
        var scene = await workspace.Projects.CreateSceneAsync(chapter.Guid, "Visible");
        const string prose = "<p>Rose\U0001D11E opens the door.</p><p>Next line.</p>";
        await workspace.Projects.WriteSceneContentAsync(chapter, scene, prose);
        var excluded = await workspace.Projects.CreateSceneAsync(chapter.Guid, "Excluded");
        excluded.ExcludeFromExport = true;
        var inactive = await workspace.Projects.CreateSceneAsync(chapter.Guid, "Inactive");
        inactive.Inactive = true;
        var archived = await workspace.Projects.CreateSceneAsync(chapter.Guid, "Archived");
        await workspace.Projects.ArchiveSceneAsync(chapter.Guid, archived.Id);
        var entities = new EntityService(workspace.Projects);
        await entities.SaveCharacterAsync(new CharacterData
        {
            Name = "Rose",
            Sections = [
                new() { Title = "Public", Content = "Grew up in the port." },
                new() { Title = "Hidden", Content = "Section secret", AiHidden = true }
            ]
        });
        await entities.SaveCharacterAsync(new CharacterData { Name = "Private character", Ai = AiInclusion.Never });

        using var gate = new SemaphoreSlim(1, 1);
        using var automation = new ExtensionAutomationService(workspace, gate);
        await using var server = new LocalManuscriptMcp(automation, "test");
        Assert.False(server.ReadState().Status.Running);
        await server.StartAsync();
        using var deadline = new CancellationTokenSource(TestWait.Deadline);
        await using var client = await ConnectAsync(Assert.IsType<ManuscriptMcpConnection>(server.ReadState().Connection), protocolVersion, deadline.Token);

        var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
        Assert.Equal(new[] { "book_info", "list_chapters", "list_scenes", "read_scene", "read_scene_codex" },
            tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, tool => Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint));
        var book = await CallAsync("book_info");
        Assert.Equal("Book", book.GetProperty("book").GetString());

        var chapters = await CallAsync("list_chapters", new() { ["limit"] = 1 });
        Assert.Equal(chapter.Guid, chapters.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal(1, chapters.GetProperty("nextOffset").GetInt32());
        var scenes = await CallAsync("list_scenes", new() { ["chapterId"] = chapter.Guid });
        Assert.Equal(scene.Id, Assert.Single(scenes.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        foreach (var id in new[] { excluded.Id, inactive.Id, archived.Id })
        {
            var hidden = await client.CallToolAsync("read_scene", new Dictionary<string, object?>
            {
                ["chapterId"] = chapter.Guid, ["sceneId"] = id
            }, cancellationToken: deadline.Token);
            Assert.True(hidden.IsError);
        }

        var args = new Dictionary<string, object?> { ["chapterId"] = chapter.Guid, ["sceneId"] = scene.Id, ["limit"] = 5 };
        var firstPage = await CallAsync("read_scene", args);
        Assert.Equal("Rose", firstPage.GetProperty("text").GetString());
        args["offset"] = firstPage.GetProperty("nextOffset").GetInt32();
        args["limit"] = 1;
        var clef = await CallAsync("read_scene", args);
        Assert.Equal("\U0001D11E", clef.GetProperty("text").GetString());
        args["offset"] = clef.GetProperty("nextOffset").GetInt32();
        args.Remove("limit");
        var lastPage = await CallAsync("read_scene", args);
        Assert.Contains("Next line.", lastPage.GetProperty("text").GetString());
        Assert.Equal(firstPage.GetProperty("contentHash").GetString(), lastPage.GetProperty("contentHash").GetString());

        args.Remove("offset");
        var codex = (await CallAsync("read_scene_codex", args)).GetProperty("text").GetString();
        Assert.Contains("Grew up in the port.", codex);
        Assert.DoesNotContain("Section secret", codex);
        Assert.DoesNotContain("Private character", codex);
        Assert.Equal(prose, await workspace.Projects.ReadSceneContentAsync(chapter, scene));

        async Task<JsonElement> CallAsync(string name, Dictionary<string, object?>? arguments = null)
        {
            var result = await client.CallToolAsync(name, arguments, cancellationToken: deadline.Token);
            Assert.False(result.IsError ?? false, (result.Content.FirstOrDefault() as TextContentBlock)?.Text);
            return Assert.IsType<JsonElement>(result.StructuredContent);
        }
    }

    [Fact]
    public async Task CodexReadsLocalBookAndWorldBibleRecordsAndSkipsLinkedStorage()
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        var projects = workspace.Projects;
        await projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        var chapter = await projects.CreateChapterAsync("Chapter");
        var scene = await projects.CreateSceneAsync(chapter.Guid, "Scene");
        var entities = new EntityService(projects);
        await entities.SaveCharacterAsync(new() { Name = "Local character", Ai = AiInclusion.Always });
        await entities.SaveItemAsync(new() { Name = "World item", Ai = AiInclusion.Always, IsWorldBible = true });
        var privateOverride = new CharacterData { Name = "Private book override", Ai = AiInclusion.Never };
        var eligibleLink = new CharacterData { Name = "Linked character", Ai = AiInclusion.Always };
        await entities.SaveCharacterAsync(new()
        {
            Id = privateOverride.Id, Name = "World override", Ai = AiInclusion.Always, IsWorldBible = true
        });
        var characterDirectory = Path.Combine(projects.ActiveBookRoot!, projects.ActiveBook!.CharacterFolder);
        foreach (var character in new[] { privateOverride, eligibleLink })
        {
            await entities.SaveCharacterAsync(character);
            var fileName = character.Id + ".json";
            var characterFile = Path.Combine(characterDirectory, fileName);
            var externalFile = Path.Combine(_temp.Path, fileName);
            File.Move(characterFile, externalFile);
            File.CreateSymbolicLink(characterFile, externalFile);
        }

        await entities.SaveLocationAsync(new() { Name = "Linked location", Ai = AiInclusion.Always });
        var locationDirectory = Path.Combine(projects.ActiveBookRoot!, projects.ActiveBook.LocationFolder);
        var otherDirectory = Path.Combine(_temp.Path, "other-locations");
        Directory.Move(locationDirectory, otherDirectory);
        Directory.CreateSymbolicLink(locationDirectory, otherDirectory);

        using var gate = new SemaphoreSlim(1, 1);
        using var scope = new AutomationSession(workspace, gate);
        using var deadline = new CancellationTokenSource(TestWait.Deadline);
        var codex = await scope.ReadCodexAsync(chapter.Guid, scene.Id, 0, 4000, deadline.Token);

        Assert.Contains("Local character", codex.Text);
        Assert.Contains("World item", codex.Text);
        Assert.DoesNotContain("World override", codex.Text);
        Assert.DoesNotContain("Linked character", codex.Text);
        Assert.DoesNotContain("Linked location", codex.Text);
    }

    [Fact]
    public async Task ADeletedSceneFileIsUnavailableEvenWithTheRevisionOfABlankScene()
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        var projects = workspace.Projects;
        await projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        var chapter = await projects.CreateChapterAsync("Chapter");
        var scene = await projects.CreateSceneAsync(chapter.Guid, "Scene");
        using var gate = new SemaphoreSlim(1, 1);
        using var scope = new AutomationSession(workspace, gate) { WriteEnabled = true };
        using var deadline = new CancellationTokenSource(TestWait.Deadline);
        var ct = deadline.Token;
        var blank = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        var file = projects.GetSceneFilePath(chapter, scene);
        File.Delete(file);

        await Assert.ThrowsAsync<AutomationException>(() => scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct));
        await Assert.ThrowsAsync<AutomationException>(() => scope.ReplaceSceneTextAsync(chapter.Guid, scene.Id, blank.SceneRevision!, "", "New prose", ct));

        // The commit must also fail if deletion occurs after the initial scene read.
        var reference = new SceneRef(projects.ActiveBook!.Id, projects.ActiveBook.ActiveDraftId!, chapter.Guid, scene.Id);
        var request = new WritingCommitRequest(Guid.NewGuid().ToString("N"), 0,
            [new(reference, 0, "", "<p>New prose</p>", blank.SceneRevision)], []);
        var snapshotRequested = false;
        var result = await new WritingMutationCoordinator(workspace).CommitWithSnapshotAsync(request, () =>
        {
            snapshotRequested = true;
            return Task.CompletedTask;
        }, ct);
        Assert.Equal("retryable", result.Status);
        Assert.False(snapshotRequested);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task DesktopRpcRevokesConnectionOnDraftSwitchAndRestartUsesANewToken()
    {
        await using var workspace = CreateHost();
        using var rpc = AttachTo(workspace);
        await rpc.InvokeAsync<object>("project/create", _temp.Path, "Novel", "Book");
        var projects = workspace.Workspace.Projects;
        var draft = await projects.CreateDraftAsync("Another draft");

        Assert.Null(await rpc.InvokeAsync<string?>("extensions/webviewMessage", McpExtension.ExtensionId,
            McpExtension.ViewKey, """{"id":1,"action":"status"}"""));
        await InstallExtensionAsync(rpc);

        async Task<ManuscriptMcpConnection> StartAsync()
        {
            var panel = await PanelAsync(rpc, "start");
            Assert.Null(panel.Error);
            Assert.True(panel.Status.Running);
            return Assert.IsType<ManuscriptMcpConnection>(panel.Connection);
        }

        var oldConnection = await StartAsync();
        await projects.ReloadSharedProjectAsync();
        Assert.True((await PanelAsync(rpc, "status")).Status.Running);
        Assert.Equal(oldConnection, (await PanelAsync(rpc, "status")).Connection);
        using var http = new HttpClient { Timeout = TestWait.Deadline, BaseAddress = new Uri(oldConnection.Url) };
        Assert.Equal("127.0.0.1", http.BaseAddress.Host);
        Assert.Equal(HttpStatusCode.Unauthorized, await ProbeAsync(http));
        Assert.Equal(HttpStatusCode.Unauthorized, await ProbeAsync(http, "wrong-token"));
        Assert.Equal(HttpStatusCode.Forbidden, await ProbeAsync(http, oldConnection.Token, origin: "https://untrusted.invalid"));
        Assert.Equal(HttpStatusCode.Forbidden, await ProbeAsync(http, oldConnection.Token, host: "untrusted.invalid"));

        await rpc.InvokeAsync<object>("project/switchDraft", draft.Id);
        Assert.False((await PanelAsync(rpc, "status")).Status.Running);
        await Assert.ThrowsAsync<HttpRequestException>(() => ProbeAsync(http, oldConnection.Token));

        var newConnection = await StartAsync();
        Assert.NotEqual(oldConnection.Token, newConnection.Token);
        using var restarted = new HttpClient { Timeout = TestWait.Deadline, BaseAddress = new Uri(newConnection.Url) };
        Assert.Equal(HttpStatusCode.Unauthorized, await ProbeAsync(restarted, oldConnection.Token));
        Assert.False((await PanelAsync(rpc, "stop")).Status.Running);
        await Assert.ThrowsAsync<HttpRequestException>(() => ProbeAsync(restarted, newConnection.Token));
    }

    [Fact]
    public async Task StaleScopesAndInvalidInputsAreRejectedAndStoppingCancelsQueuedReads()
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        await workspace.Projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        var chapter = await workspace.Projects.CreateChapterAsync("Chapter");
        var scene = await workspace.Projects.CreateSceneAsync(chapter.Guid, "Scene");
        using var gate = new SemaphoreSlim(1, 1);
        using var scope = new AutomationSession(workspace, gate);
        using var deadline = new CancellationTokenSource(TestWait.Deadline);
        var ct = deadline.Token;

        await Assert.ThrowsAsync<AutomationException>(() => scope.ListScenesAsync("absent", 0, 50, ct));
        await Assert.ThrowsAsync<AutomationException>(() => scope.ListChaptersAsync(-1, 50, ct));
        await Assert.ThrowsAsync<AutomationException>(() => scope.ReadSceneAsync(chapter.Guid, scene.Id, 100, 5, ct));

        // An edited file identity must not be exposed under a stale scene ID or repaired by a read.
        var scenePath = workspace.Projects.GetSceneFilePath(chapter, scene);
        var mismatched = FileFrontMatter.Build("different-id") + "<p>Different scene.</p>";
        await File.WriteAllTextAsync(scenePath, mismatched, ct);
        await Assert.ThrowsAsync<AutomationException>(() => scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 5, ct));
        Assert.Equal(mismatched, await File.ReadAllTextAsync(scenePath, ct));

        var draft = await workspace.Projects.CreateDraftAsync("Other draft", workspace.Projects.ActiveBook!.ActiveDraftId);
        var otherDraftRoot = Path.Combine(workspace.Projects.ActiveBookRoot!, "Drafts", draft.FolderName);
        var outside = Path.Combine(otherDraftRoot, Path.GetRelativePath(workspace.Projects.ActiveDraftRoot!, scenePath));
        await File.WriteAllTextAsync(outside, FileFrontMatter.Build(scene.Id) + "<p>Other draft text.</p>", ct);
        File.Delete(scenePath);
        File.CreateSymbolicLink(scenePath, outside);
        try
        {
            var error = await Assert.ThrowsAsync<AutomationException>(() => scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 5, ct));
            Assert.Contains("outside the shared draft", error.Message);
        }
        finally { File.Delete(scenePath); }

        await gate.WaitAsync(ct);
        try
        {
            var queued = scope.GetBookAsync(ct);
            Assert.False(queued.IsCompleted);
            scope.Stop();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(ct));
        }
        finally { gate.Release(); }

        using var stale = new AutomationSession(workspace, gate);
        workspace.Projects.CloseProject();
        await Assert.ThrowsAsync<AutomationException>(() => stale.GetBookAsync(ct));
    }

    [Fact]
    public async Task AutomationAvailabilityNotifiesRemainingSubscribersAndRevokesClosedDrafts()
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        using var gate = new SemaphoreSlim(1, 1);
        using var automation = new ExtensionAutomationService(workspace, gate);
        var availability = new List<bool>();
        automation.AvailabilityChanged += () => throw new InvalidOperationException("Extension callback failed");
        automation.AvailabilityChanged += () => availability.Add(automation.CanOpenSession);

        await workspace.Projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        automation.RevokeChangedScopes();
        automation.RevokeChangedScopes();
        using var scope = automation.OpenSession();
        Assert.False(scope.Stopped.IsCancellationRequested);

        workspace.Projects.CloseProject();
        automation.RevokeChangedScopes();

        Assert.Equal(new[] { true, false }, availability);
        Assert.True(scope.Stopped.IsCancellationRequested);
    }

    [Fact]
    public async Task AutomationStopToleratesThrowingCancellationCallbacksAndReleasedLeases()
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        await workspace.Projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        using var gate = new SemaphoreSlim(1, 1);
        using var scope = new AutomationSession(workspace, gate);
        var notified = false;
        using var observer = scope.Stopped.Register(() => notified = true);
        using var throwing = scope.Stopped.Register(() => throw new InvalidOperationException("Extension callback failed"));

        scope.Stop();
        Assert.True(scope.Stopped.IsCancellationRequested);
        Assert.True(notified);

        scope.Dispose();
        scope.Stop();
    }

    [Fact]
    public async Task DrainingWaitsForShutdownAlreadyInProgress()
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        await workspace.Projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        using var gate = new SemaphoreSlim(1, 1);
        using var automation = new ExtensionAutomationService(workspace, gate);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        await using var server = new LocalManuscriptMcp(automation, "test")
        {
            StartServer = app =>
            {
                app.Lifetime.ApplicationStopping.Register(() =>
                {
                    stopping.TrySetResult();
                    release.Wait(TestWait.Deadline);
                });
                return app.StartAsync();
            }
        };
        await server.StartAsync();
        automation.Dispose();
        await stopping.Task.WaitAsync(TestWait.Deadline);
        var drain = server.DrainRevokedSessionAsync();
        try { Assert.False(drain.IsCompleted); }
        finally { release.Set(); }
        await drain.WaitAsync(TestWait.Deadline);
        Assert.False(server.ReadState().Status.Running);
    }

    [Fact]
    public async Task FailedListenerStartsLeaveNoConnectionAndCanBeRetried()
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        await workspace.Projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        using var gate = new SemaphoreSlim(1, 1);
        using var automation = new ExtensionAutomationService(workspace, gate);
        using var server = new LocalManuscriptMcp(automation, "test")
        {
            StartServer = _ => throw new IOException("Listener failed")
        };
        await Assert.ThrowsAsync<IOException>(() => server.StartAsync());
        Assert.False(server.ReadState().Status.Running);
        Assert.Null(server.ReadState().Connection);

        server.StartServer = static app => app.StartAsync();
        await server.StartAsync();
        var started = server.ReadState();
        await server.StartAsync();
        Assert.Equal(started, server.ReadState());
        Assert.True(started.Status.Running);
    }

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task DesktopWriteAccessControlsDiscoveryAndCommitsRecoverableConflictCheckedEdits(string protocolVersion)
    {
        await using var host = CreateHost();
        using var rpc = AttachTo(host);
        await rpc.InvokeAsync<object>("project/create", _temp.Path, "Novel", "Book");
        var projects = host.Workspace.Projects;
        var chapter = await projects.CreateChapterAsync("First chapter");
        var scene = await projects.CreateSceneAsync(chapter.Guid, "Scene");
        const string originalHtml = "<p>Her <em>small</em> boat drifted.</p><p>Farther out.</p>";
        await projects.WriteSceneContentAsync(chapter, scene, originalHtml);

        await InstallExtensionAsync(rpc);
        var started = await PanelAsync(rpc, "start");
        Assert.Null(started.Error);
        var status = started.Status;
        var connection = Assert.IsType<ManuscriptMcpConnection>(started.Connection);
        Assert.False(status.WriteEnabled);
        Assert.NotNull((await PanelAsync(rpc, "sceneEdits", "http://127.0.0.1/changed", true)).Error);

        using var deadline = new CancellationTokenSource(TestWait.Deadline);
        var ct = deadline.Token;
        await using var client = await ConnectAsync(connection, protocolVersion, ct);
        var args = new Dictionary<string, object?> { ["chapterId"] = chapter.Guid, ["sceneId"] = scene.Id };
        var read = await client.CallToolAsync("read_scene", args, cancellationToken: ct);
        args["sceneRevision"] = Assert.IsType<JsonElement>(read.StructuredContent).GetProperty("sceneRevision").GetString();
        args["originalText"] = "small";
        args["replacementText"] = "<bright>";

        ValueTask<CallToolResult> ReplaceAsync() => client.CallToolAsync("replace_scene_text", args, cancellationToken: ct);
        async Task<bool> HasEditToolAsync()
            => (await client.ListToolsAsync(cancellationToken: ct)).Any(tool => tool.Name == "replace_scene_text");
        async Task<ManuscriptMcpStatus> SetWriteAsync(bool enabled)
            => (await PanelAsync(rpc, "sceneEdits", status.Url, enabled)).Status;

        Assert.False(await HasEditToolAsync());
        Assert.True((await ReplaceAsync()).IsError);
        Assert.True((await SetWriteAsync(true)).WriteEnabled);
        Assert.True(await HasEditToolAsync());

        host.Workspace.Editing.Set(chapter.Guid, scene.Id, true);
        Assert.True((await ReplaceAsync()).IsError);
        host.Workspace.Editing.Set(chapter.Guid, scene.Id, false);

        var edited = await ReplaceAsync();
        Assert.False(edited.IsError ?? false, (edited.Content.FirstOrDefault() as TextContentBlock)?.Text);
        Assert.Equal("<p>Her <em>&lt;bright&gt;</em> boat drifted.</p><p>Farther out.</p>",
            await projects.ReadSceneContentAsync(chapter, scene));
        var snapshots = new SnapshotService(projects, host.Workspace.FileService);
        Assert.Equal(originalHtml, Assert.Single(await snapshots.ListAsync(scene)).Content);
        Assert.True((await ReplaceAsync()).IsError);

        args["sceneRevision"] = Assert.IsType<JsonElement>(edited.StructuredContent).GetProperty("sceneRevision").GetString();
        args["originalText"] = "<bright>";
        args["replacementText"] = "quiet";
        Assert.False((await SetWriteAsync(false)).WriteEnabled);
        Assert.False(await HasEditToolAsync());
        Assert.True((await ReplaceAsync()).IsError);
        Assert.False((await client.CallToolAsync("read_scene", args, cancellationToken: ct)).IsError ?? false);
        Assert.Equal(connection, (await PanelAsync(rpc, "status")).Connection);

        await rpc.InvokeAsync<object>("extensions/setEnabled", McpExtension.ExtensionId, false);
        using var stopped = new HttpClient { Timeout = TestWait.Deadline, BaseAddress = new Uri(connection.Url) };
        await Assert.ThrowsAsync<HttpRequestException>(() => ProbeAsync(stopped, connection.Token));
        await rpc.InvokeAsync<object>("extensions/setEnabled", McpExtension.ExtensionId, true);
        var restarted = await PanelAsync(rpc, "start");
        Assert.Null(restarted.Error);
        Assert.False(restarted.Status.WriteEnabled);
        Assert.NotEqual(connection.Token, restarted.Connection?.Token);
    }

    [Fact]
    public async Task EditRejectsAmbiguousPassagesAndLinkedStorageAndCanStartABlankScene()
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        await workspace.Projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        var projects = workspace.Projects;
        var chapter = await projects.CreateChapterAsync("First chapter");
        var scene = await projects.CreateSceneAsync(chapter.Guid, "Scene");
        using var gate = new SemaphoreSlim(1, 1);
        using var scope = new AutomationSession(workspace, gate) { WriteEnabled = true };
        var ct = CancellationToken.None;

        var blank = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        var created = await scope.ReplaceSceneTextAsync(chapter.Guid, scene.Id, blank.SceneRevision!, "", "banana and banana", ct);
        Task<SceneEditResult> ReplaceAsync(string original, string replacement, string? hash = null)
            => scope.ReplaceSceneTextAsync(chapter.Guid, scene.Id, hash ?? created.SceneRevision, original, replacement, ct);

        await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("banana", "pear"));
        await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("banana", "two\nlines"));
        await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("banana", "banana"));
        var sceneFile = projects.GetSceneFilePath(chapter, scene);
        var linkedFile = Path.Combine(projects.ActiveDraftRoot!, "linked-prose.txt");
        File.Move(sceneFile, linkedFile);
        File.CreateSymbolicLink(sceneFile, linkedFile);
        try
        {
            var error = await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("banana and", "mango and"));
            Assert.Contains("linked", error.Message);
        }
        finally
        {
            File.Delete(sceneFile);
            File.Move(linkedFile, sceneFile);
        }

        var snapshots = Path.Combine(projects.ActiveDraftRoot!, projects.ActiveBook!.SnapshotFolder, scene.Id);
        var externalSnapshots = Path.Combine(_temp.Path, "other-snapshots");
        Directory.Move(snapshots, externalSnapshots);
        Directory.CreateSymbolicLink(snapshots, externalSnapshots);
        try
        {
            var error = await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("banana and", "mango and"));
            Assert.Contains("draft storage is linked", error.Message);
        }
        finally
        {
            Directory.Delete(snapshots);
            Directory.Move(externalSnapshots, snapshots);
        }

        var history = Path.Combine(projects.ProjectRoot!, ".novalist", "word-history.jsonl");
        var externalHistory = Path.Combine(_temp.Path, "outside-history.jsonl");
        File.Move(history, externalHistory);
        File.CreateSymbolicLink(history, externalHistory);
        try
        {
            var error = await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("banana and", "mango and"));
            Assert.Contains("word history", error.Message);
        }
        finally
        {
            File.Delete(history);
            File.Move(externalHistory, history);
        }

        var journal = Path.Combine(projects.ProjectRoot!, ".novalist", "writing-operations");
        var externalJournal = Path.Combine(_temp.Path, "outside-journal");
        Directory.Move(journal, externalJournal);
        Directory.CreateSymbolicLink(journal, externalJournal);
        try
        {
            var error = await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("banana and", "mango and"));
            Assert.Contains("journal", error.Message);
        }
        finally
        {
            Directory.Delete(journal);
            Directory.Move(externalJournal, journal);
        }

        var manifest = Path.Combine(projects.ActiveDraftRoot!, "scenes.json");
        var healthyManifest = await File.ReadAllTextAsync(manifest, ct);
        await File.WriteAllTextAsync(manifest, "{", ct);
        try
        {
            await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("banana and", "mango and"));
            Assert.Equal("<p>banana and banana</p>", await projects.ReadSceneContentAsync(chapter, scene));
        }
        finally { await File.WriteAllTextAsync(manifest, healthyManifest, ct); }

        await projects.WriteSceneContentAsync(chapter, scene, "<p>Her <ins data-nl-change=\"suggestion\">new</ins> boat.</p>");
        var suggestions = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("boat", "ship", suggestions.SceneRevision));

        const string table = "<table><tr><td>sea</td><td>port</td></tr></table>";
        await projects.WriteSceneContentAsync(chapter, scene, table);
        var cells = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        Assert.Equal("sea\nport", cells.Text);
        await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("seaport", "harbour", cells.SceneRevision));
        Assert.Equal(table, await projects.ReadSceneContentAsync(chapter, scene));

        const string nested = "<ul><li>parent<ul><li>child</li></ul></li></ul>";
        await projects.WriteSceneContentAsync(chapter, scene, nested);
        var list = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        Assert.Equal("parent\nchild", list.Text);
        await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("parentchild", "new", list.SceneRevision));
        Assert.Equal(nested, await projects.ReadSceneContentAsync(chapter, scene));

        const string footnote = """<p>sea<sup class="nv-fn" data-fn-id="note">1</sup> port</p>""";
        await projects.WriteSceneContentAsync(chapter, scene, footnote);
        var annotated = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        Assert.Equal("sea\n port", annotated.Text);
        await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("sea1 port", "shore", annotated.SceneRevision));
        await Assert.ThrowsAsync<AutomationException>(() => ReplaceAsync("sea port", "shore", annotated.SceneRevision));
        await ReplaceAsync("sea", "ocean", annotated.SceneRevision);
        Assert.Equal(footnote.Replace("sea", "ocean"), await projects.ReadSceneContentAsync(chapter, scene));
    }

    [Fact]
    public async Task PlanningAccessControlsDiscoveryAndTimelineWritesOverMcp()
    {
        await using var host = CreateHost();
        using var rpc = AttachTo(host);
        await rpc.InvokeAsync<object>("project/create", _temp.Path, "Novel", "Book");
        var projects = host.Workspace.Projects;
        var book = projects.ActiveBook!;
        book.Premise.Logline = "A voyage ends at the reef.";
        book.Premise.Acts["Departure"] = "The fleet leaves the harbour.";
        await new PlotlineService(projects).CreateAsync("Vaima");
        await InstallExtensionAsync(rpc);
        var started = await PanelAsync(rpc, "start");
        Assert.Null(started.Error);
        var status = started.Status;
        var connection = Assert.IsType<ManuscriptMcpConnection>(started.Connection);

        using var deadline = new CancellationTokenSource(TestWait.Deadline);
        var ct = deadline.Token;
        await using var client = await ConnectAsync(connection, "2025-11-25", ct);
        ValueTask<CallToolResult> CallAsync(string tool, Dictionary<string, object?>? args = null)
            => client.CallToolAsync("planning_" + tool, args, cancellationToken: ct);
        async Task<JsonElement> ResultAsync(string tool, Dictionary<string, object?>? args = null)
        {
            var result = await CallAsync(tool, args);
            Assert.False(result.IsError ?? false, (result.Content.FirstOrDefault() as TextContentBlock)?.Text);
            return Assert.IsType<JsonElement>(result.StructuredContent);
        }
        async Task<ManuscriptMcpStatus> SetAccessAsync(string access)
            => (await PanelAsync(rpc, "planningAccess", status.Url, access: access)).Status;
        async Task<McpClientTool[]> PlanningToolsAsync() =>
            (await client.ListToolsAsync(cancellationToken: ct))
                .Where(tool => tool.Name.StartsWith("planning_", StringComparison.Ordinal)).ToArray();

        Assert.Equal("none", status.PlanningAccess);
        Assert.Empty(await PlanningToolsAsync());
        Assert.True((await CallAsync("list_timelines")).IsError);
        Assert.NotNull((await PanelAsync(rpc, "planningAccess", "http://127.0.0.1/stale", access: "write")).Error);
        await SetAccessAsync("read");
        Assert.Equal(6, (await PlanningToolsAsync()).Length);
        Assert.All(await PlanningToolsAsync(), t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint));
        var catalog = await ResultAsync("list_timelines");
        var revision = catalog.GetProperty("revision").GetString();
        var create = new Dictionary<string, object?> { ["name"] = "OC", ["revision"] = revision };
        Assert.True((await CallAsync("create_timeline", create)).IsError);
        var premise = await ResultAsync("get_book_premise");
        Assert.Equal("A voyage ends at the reef.", premise.GetProperty("logline").GetString());
        var act = Assert.Single(premise.GetProperty("acts").EnumerateArray());
        Assert.Equal("Departure", act.GetProperty("act").GetString());
        Assert.Equal("The fleet leaves the harbour.", act.GetProperty("summary").GetString());
        var plotlines = await ResultAsync("list_plotlines");
        Assert.Equal("Vaima", Assert.Single(plotlines.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());

        Assert.False((await SetAccessAsync("write")).WriteEnabled);
        Assert.Equal(13, (await PlanningToolsAsync()).Length);
        var track = await ResultAsync("create_timeline", create);
        Assert.True((await CallAsync("create_timeline", create)).IsError);
        var id = track.GetProperty("result").GetProperty("id").GetString();
        revision = track.GetProperty("revision").GetString();
        await rpc.InvokeAsync<object>("timeline/setActiveTimeline", id);

        var defaultEvent = await ResultAsync("save_timeline_event", new()
        {
            ["revision"] = revision, ["fields"] = new { title = "Unassigned event" },
        });
        var defaultId = defaultEvent.GetProperty("result").GetProperty("id").GetString();
        Assert.Null(Assert.Single(projects.ProjectSettings.Timeline.ManualEvents).TimelineIds);
        var removedDefault = await ResultAsync("delete_timeline_event", new()
        {
            ["revision"] = defaultEvent.GetProperty("revision").GetString(), ["eventId"] = defaultId,
        });
        revision = removedDefault.GetProperty("revision").GetString();

        var edited = await ResultAsync("save_timeline_event", new()
        {
            ["revision"] = revision,
            ["fields"] = new { title = "Vaima begins", date = "2030-01-01", timelineIds = new[] { id } },
        });
        var eventId = edited.GetProperty("result").GetProperty("id").GetString();
        revision = edited.GetProperty("revision").GetString();

        const string header = "Name,Date,Ends,Pin this date,Timeline name,Who Was There,Where,Category,Link to Chapter,Description";
        var import = new Dictionary<string, object?>
        {
            ["revision"] = revision,
            ["csv"] = header + "\nPirate raids,2044-01-01,,False,OC,,,,,Raids\ninvalid",
        };
        Assert.True((await CallAsync("import_timeline_outline", import)).IsError);
        Assert.Single(projects.ProjectSettings.Timeline.ManualEvents);
        import["csv"] = header + "\nPirate raids,2044-01-01,,False,OC,,,,,Raids";
        var imported = await ResultAsync("import_timeline_outline", import);
        Assert.Equal(1, imported.GetProperty("result").GetInt32());
        Assert.True((await CallAsync("import_timeline_outline", import)).IsError);
        revision = imported.GetProperty("revision").GetString();

        var page = await ResultAsync("list_timeline_events", new() { ["timelineId"] = id, ["limit"] = 1 });
        Assert.Equal(1, page.GetProperty("nextOffset").GetInt32());
        Assert.Equal(eventId, Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        Assert.Contains("Pirate raids", (await ResultAsync("export_timeline_outline")).GetProperty("text").GetString());

        var renamed = await ResultAsync("rename_timeline", new()
        {
            ["timelineId"] = id, ["name"] = "Original", ["revision"] = revision,
        });
        revision = renamed.GetProperty("revision").GetString();
        var revisedEvent = await ResultAsync("save_timeline_event", new()
        {
            ["eventId"] = eventId, ["revision"] = revision, ["fields"] = new { description = "Refuge" },
        });
        var manuscriptEvent = revisedEvent.GetProperty("result");
        Assert.Equal("2030-01-01", manuscriptEvent.GetProperty("date").GetString());
        Assert.Equal(id, manuscriptEvent.GetProperty("timelineIds")[0].GetString());
        revision = revisedEvent.GetProperty("revision").GetString();
        var deleted = await ResultAsync("delete_timeline_event", new() { ["eventId"] = eventId, ["revision"] = revision });
        var removed = await ResultAsync("remove_timeline", new()
        {
            ["timelineId"] = id, ["disposition"] = "move", ["targetTimelineId"] = "main",
            ["revision"] = deleted.GetProperty("revision").GetString(),
        });
        Assert.Equal("Pirate raids", Assert.Single(projects.ProjectSettings.Timeline.ManualEvents).Title);
        Assert.Equal("main", Assert.Single(projects.ProjectSettings.Timeline.ManualEvents[0].TimelineIds!));

        var templates = await ResultAsync("list_timeline_templates");
        var templateId = templates.GetProperty("items")[0].GetProperty("id").GetString();
        await ResultAsync("apply_timeline_template", new()
        {
            ["templateId"] = templateId, ["revision"] = removed.GetProperty("revision").GetString(),
        });
        Assert.Equal(templateId, projects.ProjectSettings.Timeline.StructureTemplateId);
        var storedPath = Path.Combine(projects.ProjectRoot!, ".novalist", "settings.json");
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(storedPath, ct));
        var savedTimeline = saved.RootElement.GetProperty("timeline");
        Assert.Equal(templateId, savedTimeline.GetProperty("structureTemplateId").GetString());
        Assert.Contains(savedTimeline.GetProperty("manualEvents").EnumerateArray(),
            e => e.GetProperty("title").GetString() == "Pirate raids");

        await SetAccessAsync("none");
        Assert.Empty(await PlanningToolsAsync());
        Assert.True((await CallAsync("list_timelines")).IsError);
        await PanelAsync(rpc, "stop");
        var restarted = await PanelAsync(rpc, "start");
        Assert.Null(restarted.Error);
        Assert.Equal("none", restarted.Status.PlanningAccess);
    }

    [Fact]
    public async Task PlanningValidationLeavesTimelineRevisionUnchanged()
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        await workspace.Projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        using var gate = new SemaphoreSlim(1, 1);
        using var scope = new AutomationSession(workspace, gate) { PlanningAccess = "write" };
        var ct = CancellationToken.None;
        var catalog = await scope.ListTimelinesAsync(ct);
        var main = Assert.Single(catalog.Timelines);
        var revision = catalog.Revision;

        async Task RejectAsync(string message, Func<Task> edit)
        {
            var error = await Assert.ThrowsAsync<AutomationException>(edit);
            Assert.Contains(message, error.Message);
            Assert.Equal(revision, (await scope.ListTimelinesAsync(ct)).Revision);
        }

        await RejectAsync("retain at least one timeline", () =>
            scope.RemoveTimelineAsync(main.Id, "delete", null, revision, ct));
        await RejectAsync("Supply a timeline name", () => scope.CreateTimelineAsync(" ", revision, ct));
        await RejectAsync("already has that name", () =>
            scope.CreateTimelineAsync($" {main.Name.ToUpperInvariant()} ", revision, ct));
        await RejectAsync("Supply an event title", () =>
            scope.SaveTimelineEventAsync(null, new TimelineEventPatch(Title: " "), revision, ct));
        await RejectAsync("Unknown category", () => scope.SaveTimelineEventAsync(null,
            new TimelineEventPatch(Title: "Departure", CategoryId: "missing"), revision, ct));
        await RejectAsync("Unknown chapter", () => scope.SaveTimelineEventAsync(null,
            new TimelineEventPatch(Title: "Departure", LinkedChapterId: "missing"), revision, ct));
        await RejectAsync("Set dependsOnFrom to start or end", () => scope.SaveTimelineEventAsync(null,
            new TimelineEventPatch(Title: "Departure", DependsOnFrom: "middle"), revision, ct));

        var first = await scope.SaveTimelineEventAsync(null, new TimelineEventPatch(Title: "Departure"), revision, ct);
        var second = await scope.SaveTimelineEventAsync(null,
            new TimelineEventPatch(Title: "Arrival", DependsOnEventId: first.Result.Id, DependsOnFrom: "end"),
            first.Revision, ct);
        Assert.Equal(first.Result.Id, second.Result.DependsOnEventId);
        revision = second.Revision;

        await RejectAsync("would form a cycle", () => scope.SaveTimelineEventAsync(first.Result.Id,
            new TimelineEventPatch(DependsOnEventId: second.Result.Id), revision, ct));
        var events = await scope.ListTimelineEventsAsync(null, 0, 10, ct);
        Assert.Null(Assert.Single(events.Items, item => item.Id == first.Result.Id).DependsOnEventId);
    }

    [Fact]
    public async Task PlanningEditsRejectLinkedSettingsStorage()
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        await workspace.Projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        var settingsDirectory = Path.Combine(workspace.Projects.ProjectRoot!, ".novalist");
        var settingsPath = Path.Combine(settingsDirectory, "settings.json");
        string destination;

        if (OperatingSystem.IsWindows())
        {
            // Directory junctions can be created without the file-symlink privilege.
            var linkedDirectory = Path.Combine(_temp.Path, "shared-settings");
            Directory.Move(settingsDirectory, linkedDirectory);
            using var junction = Process.Start(new ProcessStartInfo("cmd.exe",
                $"/d /c mklink /J \"{settingsDirectory}\" \"{linkedDirectory}\"")
            {
                UseShellExecute = false,
                RedirectStandardError = true
            })!;
            var errorOutput = await junction.StandardError.ReadToEndAsync();
            await junction.WaitForExitAsync();
            Assert.True(junction.ExitCode == 0, errorOutput);
            destination = Path.Combine(linkedDirectory, "settings.json");
        }
        else
        {
            destination = Path.Combine(_temp.Path, "shared-settings.json");
            File.Move(settingsPath, destination);
            File.CreateSymbolicLink(settingsPath, destination);
        }

        var original = await File.ReadAllTextAsync(destination);
        using var gate = new SemaphoreSlim(1, 1);
        using var scope = new AutomationSession(workspace, gate) { PlanningAccess = "write" };
        var catalog = await scope.ListTimelinesAsync(CancellationToken.None);
        var error = await Assert.ThrowsAsync<AutomationException>(() =>
            scope.CreateTimelineAsync("OC", catalog.Revision, CancellationToken.None));
        Assert.Contains("linked", error.Message);
        Assert.Equal(original, await File.ReadAllTextAsync(destination));
    }

    private static JsonRpc AttachTo(BackendHost host)
    {
        var (serverStream, clientStream) = FullDuplexStream.CreatePair();
        host.Attach(serverStream, serverStream);
        var formatter = new SystemTextJsonFormatter();
        formatter.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        rpc.StartListening();
        return rpc;
    }

    private BackendHost CreateHost() => new(new Workspace(Path.Combine(_temp.Path, "settings"))
    {
        ExtensionsLoaderOverride = new ExtensionLoader(Path.Combine(_temp.Path, "extensions"))
    });

    private static async Task InstallExtensionAsync(JsonRpc rpc)
    {
        var installed = await rpc.InvokeAsync<JsonElement>("extensions/install",
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "McpExtension"));
        var extension = Assert.Single(installed.EnumerateArray(),
            entry => entry.GetProperty("id").GetString() == McpExtension.ExtensionId);
        Assert.True(extension.GetProperty("isEnabled").GetBoolean(), extension.ToString());
        Assert.True(!extension.TryGetProperty("loadError", out var error) ||
                    error.ValueKind == JsonValueKind.Null, extension.ToString());
    }

    private static async Task<PanelState> PanelAsync(JsonRpc rpc, string action, string? url = null,
        bool enabled = false, string? access = null)
    {
        var response = await rpc.InvokeAsync<string>("extensions/webviewMessage",
            McpExtension.ExtensionId, McpExtension.ViewKey,
            JsonSerializer.Serialize(new { id = 1, action, url, enabled, access }));
        return JsonSerializer.Deserialize<PanelState>(response, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private sealed record PanelState(ManuscriptMcpStatus Status, ManuscriptMcpConnection? Connection, string? Error);

    private static async Task<HttpStatusCode> ProbeAsync(HttpClient http, string? token = null,
        string? origin = null, string? host = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, http.BaseAddress)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (origin != null) request.Headers.Add("Origin", origin);
        request.Headers.Host = host;
        using var response = await http.SendAsync(request);
        return response.StatusCode;
    }

    private static Task<McpClient> ConnectAsync(ManuscriptMcpConnection connection, string protocolVersion, CancellationToken ct)
        => McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(connection.Url),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + connection.Token }
        }), new McpClientOptions { ProtocolVersion = protocolVersion }, cancellationToken: ct);
}
