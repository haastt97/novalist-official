using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Nerdbank.Streams;
using Novalist.Backend.Mcp;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using StreamJsonRpc;
using Xunit;

namespace Novalist.Backend.Tests;

[Collection("BackendStatics")]
public sealed class ManuscriptMcpTests : IDisposable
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
        const string prose = "<p>Rose😀 opens the door.</p><p>Next line.</p>";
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
        await using var server = new LocalManuscriptMcp(workspace, gate);
        Assert.False(server.Status().Running);
        await server.StartAsync();
        using var deadline = new CancellationTokenSource(TestWait.Deadline);
        await using var client = await ConnectAsync(server.Connection(), protocolVersion, deadline.Token);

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
        var emoji = await CallAsync("read_scene", args);
        Assert.Equal("😀", emoji.GetProperty("text").GetString());
        args["offset"] = emoji.GetProperty("nextOffset").GetInt32();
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
        using var scope = new ManuscriptMcpScope(workspace, gate);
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
        using var scope = new ManuscriptMcpScope(workspace, gate) { WriteEnabled = true };
        using var deadline = new CancellationTokenSource(TestWait.Deadline);
        var ct = deadline.Token;
        var blank = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        var file = projects.GetSceneFilePath(chapter, scene);
        File.Delete(file);

        await Assert.ThrowsAsync<McpException>(() => scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct));
        await Assert.ThrowsAsync<McpException>(() => scope.ReplaceSceneTextAsync(chapter.Guid, scene.Id, blank.SceneRevision!, "", "New prose", ct));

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
        await using var workspace = new BackendHost(Path.Combine(_temp.Path, "settings"));
        var (serverStream, clientStream) = FullDuplexStream.CreatePair();
        workspace.Attach(serverStream, serverStream);
        var formatter = new SystemTextJsonFormatter();
        formatter.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        using var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        rpc.StartListening();
        await rpc.InvokeAsync<object>("project/create", _temp.Path, "Novel", "Book");
        var projects = workspace.Workspace.Projects;
        var draft = await projects.CreateDraftAsync("Another draft");

        await Assert.ThrowsAsync<RemoteInvocationException>(() => rpc.InvokeAsync<ManuscriptMcpStatus>(
            "manuscriptMcp/start", projects.ProjectRoot, projects.ActiveBook!.Id, draft.Id));

        async Task<ManuscriptMcpConnection> StartAsync()
        {
            var status = await rpc.InvokeAsync<ManuscriptMcpStatus>("manuscriptMcp/start",
                projects.ProjectRoot, projects.ActiveBook!.Id, projects.ActiveBook.ActiveDraftId);
            Assert.True(status.Running);
            return await rpc.InvokeAsync<ManuscriptMcpConnection>("manuscriptMcp/connection");
        }

        var oldConnection = await StartAsync();
        await projects.ReloadSharedProjectAsync();
        Assert.True((await rpc.InvokeAsync<ManuscriptMcpStatus>("manuscriptMcp/status")).Running);
        Assert.Equal(oldConnection, await rpc.InvokeAsync<ManuscriptMcpConnection>("manuscriptMcp/connection"));
        using var http = new HttpClient { Timeout = TestWait.Deadline, BaseAddress = new Uri(oldConnection.Url) };
        Assert.Equal("127.0.0.1", http.BaseAddress.Host);
        Assert.Equal(HttpStatusCode.Unauthorized, await ProbeAsync(http));
        Assert.Equal(HttpStatusCode.Unauthorized, await ProbeAsync(http, "wrong-token"));
        Assert.Equal(HttpStatusCode.Forbidden, await ProbeAsync(http, oldConnection.Token, origin: "https://untrusted.invalid"));
        Assert.Equal(HttpStatusCode.Forbidden, await ProbeAsync(http, oldConnection.Token, host: "untrusted.invalid"));

        await rpc.InvokeAsync<object>("project/switchDraft", draft.Id);
        Assert.False((await rpc.InvokeAsync<ManuscriptMcpStatus>("manuscriptMcp/status")).Running);
        await Assert.ThrowsAsync<HttpRequestException>(() => ProbeAsync(http, oldConnection.Token));

        var newConnection = await StartAsync();
        Assert.NotEqual(oldConnection.Token, newConnection.Token);
        using var restarted = new HttpClient { Timeout = TestWait.Deadline, BaseAddress = new Uri(newConnection.Url) };
        Assert.Equal(HttpStatusCode.Unauthorized, await ProbeAsync(restarted, oldConnection.Token));
        Assert.False((await rpc.InvokeAsync<ManuscriptMcpStatus>("manuscriptMcp/stop")).Running);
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
        using var scope = new ManuscriptMcpScope(workspace, gate);
        using var deadline = new CancellationTokenSource(TestWait.Deadline);
        var ct = deadline.Token;

        await Assert.ThrowsAsync<McpException>(() => scope.ListScenesAsync("absent", 0, 50, ct));
        await Assert.ThrowsAsync<McpException>(() => scope.ListChaptersAsync(-1, 50, ct));
        await Assert.ThrowsAsync<McpException>(() => scope.ReadSceneAsync(chapter.Guid, scene.Id, 100, 5, ct));

        // An edited file identity must not be exposed under a stale scene ID or repaired by a read.
        var scenePath = workspace.Projects.GetSceneFilePath(chapter, scene);
        var mismatched = FileFrontMatter.Build("different-id") + "<p>Different scene.</p>";
        await File.WriteAllTextAsync(scenePath, mismatched, ct);
        await Assert.ThrowsAsync<McpException>(() => scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 5, ct));
        Assert.Equal(mismatched, await File.ReadAllTextAsync(scenePath, ct));

        var draft = await workspace.Projects.CreateDraftAsync("Other draft", workspace.Projects.ActiveBook!.ActiveDraftId);
        var otherDraftRoot = Path.Combine(workspace.Projects.ActiveBookRoot!, "Drafts", draft.FolderName);
        var outside = Path.Combine(otherDraftRoot, Path.GetRelativePath(workspace.Projects.ActiveDraftRoot!, scenePath));
        await File.WriteAllTextAsync(outside, FileFrontMatter.Build(scene.Id) + "<p>Other draft text.</p>", ct);
        File.Delete(scenePath);
        File.CreateSymbolicLink(scenePath, outside);
        try
        {
            var error = await Assert.ThrowsAsync<McpException>(() => scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 5, ct));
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

        using var stale = new ManuscriptMcpScope(workspace, gate);
        workspace.Projects.CloseProject();
        await Assert.ThrowsAsync<McpException>(() => stale.GetBookAsync(ct));
    }

    [Fact]
    public async Task FailedListenerStartsLeaveNoConnectionAndCanBeRetried()
    {
        using var workspace = new Workspace(Path.Combine(_temp.Path, "settings"));
        await workspace.Projects.CreateProjectAsync(_temp.Path, "Novel", "Book");
        using var gate = new SemaphoreSlim(1, 1);
        using var server = new LocalManuscriptMcp(workspace, gate)
        {
            StartServer = _ => throw new IOException("Listener failed")
        };
        await Assert.ThrowsAsync<IOException>(() => server.StartAsync());
        Assert.False(server.Status().Running);
        Assert.Throws<InvalidOperationException>(() => server.Connection());

        server.StartServer = static app => app.StartAsync();
        var started = await server.StartAsync();
        Assert.Equal(started, await server.StartAsync());
        Assert.True(started.Running);
    }

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task DesktopWriteAccessControlsDiscoveryAndCommitsRecoverableConflictCheckedEdits(string protocolVersion)
    {
        await using var host = new BackendHost(Path.Combine(_temp.Path, "settings"));
        var (serverStream, clientStream) = FullDuplexStream.CreatePair();
        host.Attach(serverStream, serverStream);
        var formatter = new SystemTextJsonFormatter();
        formatter.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        using var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(clientStream, clientStream, formatter));
        rpc.StartListening();
        await rpc.InvokeAsync<object>("project/create", _temp.Path, "Novel", "Book");
        var projects = host.Workspace.Projects;
        var chapter = await projects.CreateChapterAsync("First chapter");
        var scene = await projects.CreateSceneAsync(chapter.Guid, "Scene");
        const string originalHtml = "<p>Her <em>small</em> boat drifted.</p><p>Farther out.</p>";
        await projects.WriteSceneContentAsync(chapter, scene, originalHtml);

        var status = await rpc.InvokeAsync<ManuscriptMcpStatus>("manuscriptMcp/start",
            projects.ProjectRoot, projects.ActiveBook!.Id, projects.ActiveBook.ActiveDraftId);
        var connection = await rpc.InvokeAsync<ManuscriptMcpConnection>("manuscriptMcp/connection");
        Assert.False(status.WriteEnabled);
        await Assert.ThrowsAsync<RemoteInvocationException>(() => rpc.InvokeAsync<ManuscriptMcpStatus>(
            "manuscriptMcp/setWriteAccess", "http://127.0.0.1/changed", true));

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
        Task<ManuscriptMcpStatus> SetWriteAsync(bool enabled)
            => rpc.InvokeAsync<ManuscriptMcpStatus>("manuscriptMcp/setWriteAccess", status.Url, enabled);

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
        Assert.Equal(connection, await rpc.InvokeAsync<ManuscriptMcpConnection>("manuscriptMcp/connection"));

        await rpc.InvokeAsync<ManuscriptMcpStatus>("manuscriptMcp/stop");
        var restarted = await rpc.InvokeAsync<ManuscriptMcpStatus>("manuscriptMcp/start",
            projects.ProjectRoot, projects.ActiveBook!.Id, projects.ActiveBook.ActiveDraftId);
        Assert.False(restarted.WriteEnabled);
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
        using var scope = new ManuscriptMcpScope(workspace, gate) { WriteEnabled = true };
        var ct = CancellationToken.None;

        var blank = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        var created = await scope.ReplaceSceneTextAsync(chapter.Guid, scene.Id, blank.SceneRevision!, "", "banana and banana", ct);
        Task<SceneEditResult> ReplaceAsync(string original, string replacement, string? hash = null)
            => scope.ReplaceSceneTextAsync(chapter.Guid, scene.Id, hash ?? created.SceneRevision, original, replacement, ct);

        await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("banana", "pear"));
        await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("banana", "two\nlines"));
        await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("banana", "banana"));
        var sceneFile = projects.GetSceneFilePath(chapter, scene);
        var linkedFile = Path.Combine(projects.ActiveDraftRoot!, "linked-prose.txt");
        File.Move(sceneFile, linkedFile);
        File.CreateSymbolicLink(sceneFile, linkedFile);
        try
        {
            var error = await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("banana and", "mango and"));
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
            var error = await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("banana and", "mango and"));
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
            var error = await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("banana and", "mango and"));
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
            var error = await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("banana and", "mango and"));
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
            await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("banana and", "mango and"));
            Assert.Equal("<p>banana and banana</p>", await projects.ReadSceneContentAsync(chapter, scene));
        }
        finally { await File.WriteAllTextAsync(manifest, healthyManifest, ct); }

        await projects.WriteSceneContentAsync(chapter, scene, "<p>Her <ins data-nl-change=\"suggestion\">new</ins> boat.</p>");
        var suggestions = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("boat", "ship", suggestions.SceneRevision));

        const string table = "<table><tr><td>sea</td><td>port</td></tr></table>";
        await projects.WriteSceneContentAsync(chapter, scene, table);
        var cells = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        Assert.Equal("sea\nport", cells.Text);
        await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("seaport", "harbour", cells.SceneRevision));
        Assert.Equal(table, await projects.ReadSceneContentAsync(chapter, scene));

        const string nested = "<ul><li>parent<ul><li>child</li></ul></li></ul>";
        await projects.WriteSceneContentAsync(chapter, scene, nested);
        var list = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        Assert.Equal("parent\nchild", list.Text);
        await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("parentchild", "new", list.SceneRevision));
        Assert.Equal(nested, await projects.ReadSceneContentAsync(chapter, scene));

        const string footnote = """<p>sea<sup class="nv-fn" data-fn-id="note">1</sup> port</p>""";
        await projects.WriteSceneContentAsync(chapter, scene, footnote);
        var annotated = await scope.ReadSceneAsync(chapter.Guid, scene.Id, 0, 100, ct);
        Assert.Equal("sea\n port", annotated.Text);
        await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("sea1 port", "shore", annotated.SceneRevision));
        await Assert.ThrowsAsync<McpException>(() => ReplaceAsync("sea port", "shore", annotated.SceneRevision));
        await ReplaceAsync("sea", "ocean", annotated.SceneRevision);
        Assert.Equal(footnote.Replace("sea", "ocean"), await projects.ReadSceneContentAsync(chapter, scene));
    }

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
