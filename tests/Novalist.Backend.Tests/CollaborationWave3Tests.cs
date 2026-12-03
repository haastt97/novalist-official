using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Novalist.Backend.Extensions;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Sync.Client;
using Novalist.Sync.Client.Tests;
using Xunit;

namespace Novalist.Backend.Tests;

[Collection("BackendStatics")]
public sealed class CollaborationWave3Tests
{
    private const string SampleExtensionId = "com.novalist.writingtoolkit";

    [Fact]
    public async Task PersistentHostedFieldWritesIncludeAcquireBeforeAndCascadeCommaSeparatedTargets()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDir();
        await using var identity = await TestIdentityProvider.StartAsync(ct);
        await using var server = await PersistentSessionServer.StartAsync(identity.Authority, ct);
        var project = new ProjectService(new FileService());
        await project.CreateProjectAsync(temp.Path, "Novel", "Book");
        var chapter = await project.CreateChapterAsync("Opening");
        var scene = await project.CreateSceneAsync(chapter.Guid, "Arrival");
        var entities = new EntityService(project);
        var elena = new CharacterData { Name = "Elena" };
        var marcus = new CharacterData { Name = "Marcus" };
        var clara = new CharacterData
        {
            Name = "Clara",
            Relationships =
            [
                new EntityRelationship { Role = "friend", Target = "Elena" },
                new EntityRelationship { Role = "rival", Target = "Marcus" },
                new EntityRelationship { Role = "ally", Target = "Elena, Marcus" },
                new EntityRelationship { Role = "guard", Target = "Marcus, Clara" },
                new EntityRelationship { Role = "note", Target = "" }
            ]
        };
        var kingdom = new LocationData { Name = "Kingdom", IsWorld = true };
        var harbor = new LocationData { Name = "Harbor", Parent = "Kingdom" };
        var port = new LocationData { Name = "Port", Parent = "Elena" };
        await entities.SaveCharacterAsync(elena);
        await entities.SaveCharacterAsync(marcus);
        await entities.SaveCharacterAsync(clara);
        await entities.SaveLocationAsync(kingdom);
        await entities.SaveLocationAsync(harbor);
        await entities.SaveLocationAsync(port);

        await using var owner = new HostedDesktop(Path.Combine(temp.Path, "owner"), identity);
        await owner.Rpc.InvokeAsync("project/open", project.ProjectRoot);
        var research1 = (await owner.Rpc.InvokeAsync<ResearchItemDto[]>("research/save", null, "Note One", "Note", "Body 1", Array.Empty<string>(), Array.Empty<string>())).Single();
        var researchAll = await owner.Rpc.InvokeAsync<ResearchItemDto[]>("research/save", null, "Note Two", "Note", "Body 2", Array.Empty<string>(), Array.Empty<string>());
        var research2 = Assert.Single(researchAll, item => item.Id != research1.Id);
        await owner.SignInAsync(server.Address);
        var hosted = await owner.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/create", server.Address);

        // 1. Rename Elena -> Helena: exercises AcquireSharedGraphAsync, AcquireRenameReferencesAsync,
        // and comma-separated target retargeting in RenamedReferenceValue.
        var elenaDto = await owner.Rpc.InvokeAsync<JsonElement>("entities/get", "character", elena.Id);
        var elenaNameField = elenaDto.GetProperty("sharedFields").GetProperty("fields").GetProperty("name").GetGuid();
        await WriteSharedFieldAsync(owner, hosted.SessionId, elenaNameField, "Helena");

        var updatedElena = await owner.Rpc.InvokeAsync<JsonElement>("entities/get", "character", elena.Id);
        Assert.Equal("Helena", updatedElena.GetProperty("name").GetString());
        var updatedPort = await owner.Rpc.InvokeAsync<JsonElement>("entities/get", "location", port.Id);
        Assert.Equal("Helena", updatedPort.GetProperty("parent").GetString());
        var updatedClara = await owner.Rpc.InvokeAsync<JsonElement>("entities/get", "character", clara.Id);
        var claraTargets = updatedClara.GetProperty("relationships").EnumerateArray()
            .Select(item => item.GetProperty("target").GetString() ?? "").ToArray();
        Assert.Equal(["Helena", "Marcus", "Helena, Marcus", "Marcus, Clara", ""], claraTargets);

        // 2. Mark Harbor as a world: exercises AcquireSharedGraphAsync + AcquireDependentFieldWriteAsync clearing parent.
        var harborDto = await owner.Rpc.InvokeAsync<JsonElement>("entities/get", "location", harbor.Id);
        var isWorldField = harborDto.GetProperty("sharedFields").GetProperty("metadata").GetProperty("isWorld").GetGuid();
        await WriteSharedFieldAsync(owner, hosted.SessionId, isWorldField, "true");
        var updatedHarbor = await owner.Rpc.InvokeAsync<JsonElement>("entities/get", "location", harbor.Id);
        Assert.True(updatedHarbor.GetProperty("isWorld").GetBoolean());
        Assert.Equal("", updatedHarbor.GetProperty("parent").GetString());

        // 3. Add reciprocal relationship Helena -> Marcus: exercises AcquireRelationshipWritesAsync + AcquireDependentFieldWriteAsync.
        var elenaRelationshipsField = updatedElena.GetProperty("sharedFields").GetProperty("metadata").GetProperty("relationships").GetGuid();
        await WriteSharedFieldAsync(owner, hosted.SessionId, elenaRelationshipsField, """[{"role":"ally","target":"Marcus","inverseRole":"ally"}]""");
        var updatedMarcus = await owner.Rpc.InvokeAsync<JsonElement>("entities/get", "character", marcus.Id);
        Assert.Contains(updatedMarcus.GetProperty("relationships").EnumerateArray(),
            item => item.GetProperty("target").GetString() == "Helena");

        // 4. Link research items: exercises AcquireResearchLinkWritesAsync + AcquireDependentFieldWriteAsync.
        var sharedResearch = await owner.Rpc.InvokeAsync<ResearchItemDto[]>("research/list");
        var r1RelatedField = Assert.Single(sharedResearch, item => item.Id == research1.Id).SharedFields!.Fields["relatedIds"];
        await WriteSharedFieldAsync(owner, hosted.SessionId, r1RelatedField, JsonSerializer.Serialize(new[] { research2.Id }));
        var linkedResearch = await owner.Rpc.InvokeAsync<ResearchItemDto[]>("research/list");
        Assert.Contains(research1.Id, Assert.Single(linkedResearch, item => item.Id == research2.Id).RelatedIds);

        // 5. Write scene dateRange: exercises AcquireSceneDateWritesAsync + AcquireDependentFieldWriteAsync.
        var sceneMeta = await owner.Rpc.InvokeAsync<SceneMetaDto>("scenes/getMeta", chapter.Guid, scene.Id);
        var dateRangeField = sceneMeta.SharedFields!.Fields["dateRange"];
        await WriteSharedFieldAsync(owner, hosted.SessionId, dateRangeField, """{"start":"2031-04-06","end":"2031-04-07"}""");
        var updatedMeta = await owner.Rpc.InvokeAsync<SceneMetaDto>("scenes/getMeta", chapter.Guid, scene.Id);
        Assert.Equal("2031-04-06", updatedMeta.IsoDate);

        await owner.Rpc.InvokeAsync("collaboration/end");
    }

    [Fact]
    public async Task SharedRelationshipWriteSkipsLegacyTargetMissingRelationshipsKey()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDir();
        await using var identity = await TestIdentityProvider.StartAsync(ct);
        await using var server = await PersistentSessionServer.StartAsync(identity.Authority, ct);
        var project = new ProjectService(new FileService());
        await project.CreateProjectAsync(temp.Path, "Novel", "Book");
        var entities = new EntityService(project);
        var elena = new CharacterData { Name = "Elena" };
        var legacy = new CharacterData { Name = "Legacy" };
        await entities.SaveCharacterAsync(elena);
        await entities.SaveCharacterAsync(legacy);

        var legacyPath = Path.Combine(project.ActiveBookRoot!, project.ActiveBook!.CharacterFolder, legacy.Id + ".json");
        var legacyNode = JsonNode.Parse(await File.ReadAllTextAsync(legacyPath, ct))!.AsObject();
        legacyNode.Remove("relationships");
        await File.WriteAllTextAsync(legacyPath, legacyNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);

        await using var owner = new HostedDesktop(Path.Combine(temp.Path, "owner"), identity);
        await owner.Rpc.InvokeAsync("project/open", project.ProjectRoot);
        await owner.SignInAsync(server.Address);
        var hosted = await owner.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/create", server.Address);

        var elenaDto = await owner.Rpc.InvokeAsync<JsonElement>("entities/get", "character", elena.Id);
        var relationshipsField = elenaDto.GetProperty("sharedFields").GetProperty("metadata").GetProperty("relationships").GetGuid();
        await WriteSharedFieldAsync(owner, hosted.SessionId, relationshipsField, """[{"role":"mentor","target":"Legacy","inverseRole":"student"}]""");

        var updatedElena = await owner.Rpc.InvokeAsync<JsonElement>("entities/get", "character", elena.Id);
        Assert.Contains(updatedElena.GetProperty("relationships").EnumerateArray(),
            item => item.GetProperty("target").GetString() == "Legacy");
        await owner.Rpc.InvokeAsync("collaboration/end");
    }

    [Fact]
    public async Task PersistentHostedJoinAndResumeSucceedWhenExtensionRegistersEntityTypeOnOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDir();
        using var ext = new TempDir();
        DeploySampleExtension(ext.Path);
        await using var identity = await TestIdentityProvider.StartAsync(ct);
        await using var server = await PersistentSessionServer.StartAsync(identity.Authority, ct);
        var project = new ProjectService(new FileService());
        await project.CreateProjectAsync(temp.Path, "Novel", "Book");

        await using var owner = new HostedDesktop(Path.Combine(temp.Path, "owner"), identity);
        await owner.Rpc.InvokeAsync("project/open", project.ProjectRoot);
        await owner.Rpc.InvokeAsync("research/save", null, "Source", "Note", "Notes", Array.Empty<string>(), Array.Empty<string>());
        await owner.SignInAsync(server.Address);
        await owner.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/create", server.Address);
        var link = await owner.Rpc.InvokeAsync<string>("collaboration/invite", DateTimeOffset.UtcNow.AddHours(1));

        identity.Subject = "guest";
        identity.IssueAccessToken = () => "guest-token";
        var guestFiles = new OpenAddingFileService { AddDarlingsOnNextProjectWrite = true };
        await using var guest = new HostedDesktop(Path.Combine(temp.Path, "guest"), identity, fileService: guestFiles);
        guest.Host.Workspace.ExtensionsLoaderOverride = new ExtensionLoader(ext.Path);
        await guest.Host.Workspace.ExtensionsHost.LoadAllAsync();
        await guest.SignInAsync(server.Address);

        var joinedPath = Path.Combine(temp.Path, "Joined");
        var joined = await guest.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/join", server.Address, link, joinedPath);
        Assert.Equal("persistent", joined.Mode);
        Assert.True(await guest.Rpc.InvokeAsync<bool>("system/barrier"));
        Assert.Contains(new EntityService(guest.Host.Workspace.Projects).GetCustomEntityTypes(),
            type => type.TypeKey == "ext.writingtoolkit.faction");
        Assert.True(File.Exists(Path.Combine(joinedPath, ".novalist", "darlings.json")));

        // Resume with the same extension already committed on the server (covers canonical match path in TrackOpenedChanges).
        await guest.Rpc.InvokeAsync("collaboration/end");
        var resumed = await guest.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/resume");
        Assert.Equal(joined.SessionId, resumed.SessionId);
        Assert.True(await guest.Rpc.InvokeAsync<bool>("system/barrier"));
        await guest.Rpc.InvokeAsync("collaboration/end");

        // Owner disconnects, installs the extension locally, and resumes cleanly without source-hash failure.
        await owner.Rpc.InvokeAsync("collaboration/end");
        owner.Host.Workspace.ExtensionsLoaderOverride = new ExtensionLoader(ext.Path);
        await owner.Host.Workspace.ExtensionsHost.LoadAllAsync();
        await owner.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/resume");
        Assert.Contains(new EntityService(owner.Host.Workspace.Projects).GetCustomEntityTypes(),
            type => type.TypeKey == "ext.writingtoolkit.faction");
        await owner.Rpc.InvokeAsync("collaboration/end");
    }

    [Fact]
    public async Task PersistentHostedPassiveReadEnablesPresenceInUnifiedWritingWorkspace()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDir();
        await using var identity = await TestIdentityProvider.StartAsync(ct);
        await using var server = await PersistentSessionServer.StartAsync(identity.Authority, ct);
        var project = new ProjectService(new FileService());
        await project.CreateProjectAsync(temp.Path, "Novel", "Book");
        var chapter = await project.CreateChapterAsync("Opening");
        var scene = await project.CreateSceneAsync(chapter.Guid, "Arrival");

        await using var owner = new HostedDesktop(Path.Combine(temp.Path, "owner"), identity);
        await owner.Rpc.InvokeAsync("project/open", project.ProjectRoot);
        await owner.SignInAsync(server.Address);
        var hosted = await owner.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/create", server.Address);

        var book = owner.Host.Workspace.Projects.ActiveBook!;
        var passive = await owner.Rpc.InvokeAsync<SceneContentDto>("scenes/readPassive", book.Id, book.ActiveDraftId, chapter.Guid, scene.Id);
        Assert.NotNull(passive.Shared);
        Assert.Equal(hosted.SessionId, passive.Shared.SessionId);
        Assert.True(passive.Shared.Presence);
        await owner.Rpc.InvokeAsync("collaboration/end");
    }

    [Fact]
    public async Task PersistentCompactionCoordinatesWithWorkspaceHandlesTransientErrorsAndDisposesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDir();
        await using var identity = await TestIdentityProvider.StartAsync(ct);
        await using var server = await PersistentSessionServer.StartAsync(identity.Authority, ct);
        var project = new ProjectService(new FileService());
        await project.CreateProjectAsync(temp.Path, "Novel", "Book");
        var chapter = await project.CreateChapterAsync("Opening");
        await project.CreateSceneAsync(chapter.Guid, "Arrival");

        await using var owner = new HostedDesktop(Path.Combine(temp.Path, "owner"), identity);
        await owner.Rpc.InvokeAsync("project/open", project.ProjectRoot);
        await owner.SignInAsync(server.Address);
        await owner.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/create", server.Address);
        var compactor = owner.Host.Workspace.HostedProjects!;
        var defaultHistory = compactor.ReadCompactionHistory;

        // Transient errors on GetProjectHistoryAsync are caught without disabling future compactions.
        compactor.ReadCompactionHistory = (_, _, _) => Task.FromException<HostedProjectHistory>(new HttpRequestException("Network dropped."));
        Assert.False(await compactor.CompactIfDueAsync(ct));
        compactor.ReadCompactionHistory = (_, _, _) => Task.FromException<HostedProjectHistory>(new OperationCanceledException("Per-call timeout."));
        Assert.False(await compactor.CompactIfDueAsync(ct));
        compactor.ReadCompactionHistory = defaultHistory;

        // Transient errors on CompactAsync (RemoteRpcException / TimeoutException) are caught.
        compactor.CompactionDue = (_, _) => true;
        owner.Documents.BeforeCapture = _ => Task.FromException(new TimeoutException("Timed out during capture."));
        Assert.False(await compactor.CompactIfDueAsync(ct));
        owner.Documents.BeforeCapture = _ => Task.FromException(new OperationCanceledException("Per-call capture timeout."));
        Assert.False(await compactor.CompactIfDueAsync(ct));

        // Compaction capture is coordinated through Workspace.Coordinator (mutual exclusion with RPCs).
        var enteredCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Documents.BeforeCapture = async _ =>
        {
            enteredCapture.TrySetResult();
            await releaseCapture.Task;
        };
        var compacting = Task.Run(() => compactor.CompactIfDueAsync(ct), ct);
        await enteredCapture.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var barrier = owner.Rpc.InvokeAsync<bool>("system/barrier");
        await Task.Delay(100, ct);
        Assert.False(barrier.IsCompleted);
        releaseCapture.TrySetResult();
        owner.Documents.BeforeCapture = null;
        Assert.True(await compacting.WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.True(await barrier.WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.Equal(1, server.Compactions);
        await owner.Rpc.InvokeAsync("collaboration/end");

        // Even if the background CompactionChecks task faults unexpectedly, DisposeAsync catches it and clears current.
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        compactor.CompactionCheckInterval = TimeSpan.FromMilliseconds(10);
        compactor.CompactionCheckJitter = TimeSpan.Zero;
        compactor.CompactionDue = (_, _) =>
        {
            faulted.TrySetResult();
            throw new NotSupportedException("Unexpected compaction loop fault.");
        };
        await owner.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/resume");
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await Task.Delay(50, ct);
        await owner.Rpc.InvokeAsync("collaboration/end");
        Assert.Null(await owner.Rpc.InvokeAsync<HostedSessionDto?>("collaboration/status"));
        compactor.CompactionCheckInterval = TimeSpan.FromMinutes(15);
        compactor.CompactionDue = (_, _) => false;
        var reopened = await owner.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/resume");
        Assert.Equal("persistent", reopened.Mode);
        await owner.Rpc.InvokeAsync("collaboration/end");
    }

    [Fact]
    public async Task DeletingPersistentSharedProjectCleansSavedConnectionMergeFilesAndCredentialsWithoutDisconnectToast()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDir();
        await using var identity = await TestIdentityProvider.StartAsync(ct);
        await using var server = await PersistentSessionServer.StartAsync(identity.Authority, ct);
        var project = new ProjectService(new FileService());
        await project.CreateProjectAsync(temp.Path, "Novel", "Book");
        var chapter = await project.CreateChapterAsync("Opening");
        var scene = await project.CreateSceneAsync(chapter.Guid, "Arrival");

        var settingsDir = Path.Combine(temp.Path, "owner");
        await using var owner = new HostedDesktop(settingsDir, identity);
        await owner.Rpc.InvokeAsync("project/open", project.ProjectRoot);
        await owner.SignInAsync(server.Address);
        var hosted = await owner.Rpc.InvokeAsync<HostedSessionDto>("collaboration/persistent/create", server.Address);
        Assert.NotNull(await owner.Rpc.InvokeAsync<SavedHostedProjectDto?>("collaboration/saved"));

        var persistentDir = Path.Combine(settingsDir, "Collaboration", "persistent");
        var projectsDir = Path.Combine(persistentDir, "projects");
        var mergeDir = Path.Combine(persistentDir, "merge");
        Assert.Single(Directory.GetFiles(projectsDir, "*.json"));
        var baseJson = Assert.Single(Directory.GetFiles(mergeDir, "*.base.json"));
        Assert.Single(Directory.GetFiles(mergeDir, "*.base.zip"));
        var pendingJson = baseJson[..^".base.json".Length] + ".pending.json";
        await File.WriteAllTextAsync(pendingJson, "{}", ct);
        Assert.Contains(owner.Credentials.Keys, key => key.StartsWith("project:", StringComparison.Ordinal));

        var notifications = new ConcurrentQueue<object>();
        var originalNotify = owner.Host.Workspace.Coordinator!.Notify!;
        owner.Host.Workspace.Coordinator.Notify = (method, payload) =>
        {
            if (method == "ui/showNotification") notifications.Enqueue(payload);
            return originalNotify(method, payload);
        };

        await owner.Rpc.InvokeAsync("collaboration/deleteSharedProject");

        Assert.Null(await owner.Rpc.InvokeAsync<HostedSessionDto?>("collaboration/status"));
        Assert.Null(await owner.Rpc.InvokeAsync<SavedHostedProjectDto?>("collaboration/saved"));
        Assert.Empty(Directory.GetFiles(projectsDir));
        Assert.Empty(Directory.GetFiles(mergeDir));
        Assert.DoesNotContain(owner.Credentials.Keys, key => key.StartsWith("project:", StringComparison.Ordinal));
        Assert.Empty(notifications);
        Assert.True(File.Exists(project.GetSceneFilePath(chapter, scene)));
    }

    private static async Task WriteSharedFieldAsync(HostedDesktop desktop, Guid sessionId, Guid itemId, string value)
    {
        var focus = Guid.NewGuid();
        await desktop.Rpc.InvokeAsync("collaboration/acquireField", sessionId, itemId, focus);
        await desktop.Rpc.InvokeAsync("collaboration/writeField", sessionId, itemId, focus, value);
        await desktop.Rpc.InvokeAsync("collaboration/releaseField", sessionId, itemId, focus);
    }

    private static void DeploySampleExtension(string extRoot)
    {
        var dir = Path.Combine(extRoot, "Sample");
        Directory.CreateDirectory(dir);
        var dll = Path.Combine(AppContext.BaseDirectory, "Novalist.Sdk.Example.dll");
        File.Copy(dll, Path.Combine(dir, "Novalist.Sdk.Example.dll"));
        File.WriteAllText(Path.Combine(dir, "extension.json"),
            $$"""{ "id": "{{SampleExtensionId}}", "name": "Sample", "entryAssembly": "Novalist.Sdk.Example.dll" }""");
    }

    private sealed class OpenAddingFileService : FileService, IFileService
    {
        internal bool AddDarlingsOnNextProjectWrite { get; set; }

        public new Task WriteTextAsync(string path, string content)
            => WriteBytesAsync(path, Encoding.UTF8.GetBytes(content));

        public new async Task WriteBytesAsync(string path, byte[] bytes)
        {
            await base.WriteBytesAsync(path, bytes);
            if (AddDarlingsOnNextProjectWrite && path.EndsWith("project.json", StringComparison.OrdinalIgnoreCase))
            {
                AddDarlingsOnNextProjectWrite = false;
                await base.WriteTextAsync(Path.Combine(Path.GetDirectoryName(path)!, "darlings.json"), "[]");
            }
        }
    }
}
