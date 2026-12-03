using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Nerdbank.Streams;
using Novalist.Backend;
using Novalist.Backend.ImportApi;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Utilities;
using Novalist.Sdk;
using Novalist.Sdk.Hooks;
using Novalist.Sdk.Models.Narration;
using Novalist.Sdk.Services;
using Xunit;

namespace Novalist.Backend.Tests;

[Collection("BackendStatics")]
public sealed class ExportImportNarrationWave6BackendTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private string PathIn(string name) => Path.Combine(_dir.Path, name);

    private async Task<Workspace> OpenWorkspaceAsync(string folderName = "proj", IFileService? fileService = null)
    {
        var root = PathIn(folderName);
        Directory.CreateDirectory(root);
        var workspace = new Workspace(Path.Combine(root, "settings"), fileService: fileService);
        await workspace.Projects.CreateProjectAsync(root, "Wave6Novel", "Book One");
        await workspace.OpenProjectAsync(workspace.Projects.ProjectRoot!);
        return workspace;
    }

    // ── Bug 14: ExportRpc.PreviewAsync includes box-set volumes ──

    [Fact]
    public async Task ExportRpcPreview_IncludesSelectedBoxSetBookIds()
    {
        using var workspace = await OpenWorkspaceAsync("boxset");
        var book1Id = workspace.Projects.ActiveBook!.Id;
        var ch1 = await workspace.Projects.CreateChapterAsync("V1 Ch1");
        var sc1 = await workspace.Projects.CreateSceneAsync(ch1.Guid, "S1");
        await workspace.WriteSceneAsync(ch1.Guid, sc1.Id, "<p>One two three.</p>", "One two three.");

        var book2 = await workspace.Projects.CreateBookAsync("Book Two");
        await workspace.Projects.SwitchBookAsync(book2.Id);
        var ch2 = await workspace.Projects.CreateChapterAsync("V2 Ch1");
        var sc2 = await workspace.Projects.CreateSceneAsync(ch2.Guid, "S2");
        await workspace.WriteSceneAsync(ch2.Guid, sc2.Id, "<p>Four five six seven.</p>", "Four five six seven.");
        await workspace.Projects.SaveScenesAsync();
        await workspace.Projects.SwitchBookAsync(book1Id);

        var rpc = new ExportRpc(workspace);
        var single = await rpc.PreviewAsync([ch1.Guid]);
        var combined = await rpc.PreviewAsync([ch1.Guid], includedBookIds: [book2.Id]);

        Assert.Equal(1, single.Chapters);
        Assert.Equal(3, single.Words);
        Assert.Equal(3, combined.Chapters); // V1 Ch1 + Volume Two divider + V2 Ch1
        Assert.Equal(7, combined.Words);
    }

    // ── Bug 15: Scrivener import restores home book & draft even if FillAsync throws ──

    [Fact]
    public async Task ScrivenerImport_RestoresHomeDraftAndBook_OnFailureInsideTargetSwitch()
    {
        var failToggle = new FailOnSceneWriteFileService(new FileService());
        using var workspace = await OpenWorkspaceAsync("scriv-restore", failToggle);
        var homeBookId = workspace.Projects.ActiveBook!.Id;
        var homeDraftId = workspace.Projects.ActiveBook!.ActiveDraftId;

        var scrivDir = PathIn("fail.scriv");
        var dataDir = Path.Combine(scrivDir, "Files", "Data");
        foreach (var id in new[] { "D1", "B1" })
        {
            Directory.CreateDirectory(Path.Combine(dataDir, id));
            await File.WriteAllTextAsync(Path.Combine(dataDir, id, "content.rtf"), @"{\rtf1\ansi Hello}");
        }
        var scrivx = Path.Combine(scrivDir, "fail.scrivx");
        await File.WriteAllTextAsync(scrivx, """
            <?xml version="1.0" encoding="UTF-8"?>
            <ScrivenerProject Version="2.0">
              <Binder>
                <BinderItem UUID="D1" Type="Text"><Title>Alt Draft</Title></BinderItem>
                <BinderItem UUID="B1" Type="Text"><Title>Side Book</Title></BinderItem>
              </Binder>
            </ScrivenerProject>
            """);

        var rpc = new ManuscriptImportRpc(workspace);

        // Fail while writing Draft target -> home draft must be restored by finally
        failToggle.FailNovalistWrites = true;
        await Assert.ThrowsAsync<IOException>(() =>
            rpc.RunAsync(scrivx, [new ImportMappingDto("D1", "draft")]));
        Assert.Equal(homeBookId, workspace.Projects.ActiveBook!.Id);
        Assert.Equal(homeDraftId, workspace.Projects.ActiveBook!.ActiveDraftId);

        // Fail while writing Book target -> home book must be restored by finally
        await Assert.ThrowsAsync<IOException>(() =>
            rpc.RunAsync(scrivx, [new ImportMappingDto("B1", "book")]));
        Assert.Equal(homeBookId, workspace.Projects.ActiveBook!.Id);
        Assert.Equal(homeDraftId, workspace.Projects.ActiveBook!.ActiveDraftId);
    }

    // ── Bug 16: LocalImportApi percent-decodes custom type key in /v1/types/{key}/schema ──

    [Fact]
    public async Task LocalImportApi_UnescapesPercentEncodedCustomTypeKeyInSchemaRoute()
    {
        using var workspace = await OpenWorkspaceAsync("import-api");
        var entities = new EntityService(workspace.Projects);
        await entities.SaveCustomEntityTypeAsync(new CustomEntityTypeDefinition
        {
            TypeKey = "ext.demo.star_ship",
            DisplayName = "Star Ship",
            FolderName = "StarShips"
        });

        using var api = new LocalImportApi(workspace, new(1, 1));
        var status = await api.StartAsync("API Test");
        using var client = new HttpClient { BaseAddress = new Uri(status.Url! + "/") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", status.Token);

        using var response = await client.GetAsync("types/ext%2Edemo%2Estar_ship/schema");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var schema = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("ext.demo.star_ship", schema["properties"]!["target"]!["const"]!.GetValue<string>());
    }

    // ── Bugs 17, 20, 21: VoiceEngineRpc duplicate keys, scoped audition, stop/again lock ──

    [Fact]
    public async Task VoiceEngineRpc_DisambiguatesDuplicateKeysAcrossScenes_AndAuditionHonorsVoiceScope()
    {
        using var workspace = await OpenWorkspaceAsync("voice-rpc");
        var engine = new StubVoiceEngine();
        workspace.ExtensionsHost.VoiceEngines.Add(engine);
        try
        {
            var ch = await workspace.Projects.CreateChapterAsync("Ch 1");
            var s1 = await workspace.Projects.CreateSceneAsync(ch.Guid, "Scene A");
            var s2 = await workspace.Projects.CreateSceneAsync(ch.Guid, "Scene B");
            await workspace.WriteSceneAsync(ch.Guid, s1.Id, "<p>Same sentence.</p>", "Same sentence.");
            await workspace.WriteSceneAsync(ch.Guid, s2.Id, "<p>Same sentence.</p>", "Same sentence.");

            var voiceStore = new VoiceStore(workspace.Projects, workspace.FileService);
            await voiceStore.SaveAsync(
                new DesignedVoice("v-default", "Default", "", StubVoiceEngine.Id, "wav", 24000, DateTime.UtcNow.ToString("O")),
                [1, 2, 3]);
            await voiceStore.SaveAsync(
                new DesignedVoice("v-scoped", "Scoped", "", StubVoiceEngine.Id, "wav", 24000, DateTime.UtcNow.ToString("O")),
                [4, 5, 6]);

            var cast = new VoiceCast(workspace.Projects, workspace.FileService);
            var sheet = await cast.ReadAsync();
            sheet.NarratorVoiceId = "v-default";
            sheet.Overrides.Add(new VoiceOverride
            {
                CharacterId = string.Empty,
                Chapter = ch.Guid,
                Scene = "Scene B",
                VoiceId = "v-scoped"
            });
            await cast.WriteAsync(sheet);

            var cache = new NarrationClipCache(PathIn("voice-cache"));
            var rpc = new VoiceEngineRpc(workspace, cache);

            // Render across both scenes in one window -> duplicate key disambiguated & both clips returned in order
            var rendered = await rpc.RenderAsync(0, 4);
            Assert.Equal(2, rendered.Clips.Length);
            Assert.All(rendered.Clips, c => Assert.NotNull(c.Clip));

            // Audition line in Scene B uses the scene-scoped voice "v-scoped" rather than book-wide "v-default"
            engine.VoicesUsed.Clear();
            var auditioned = await rpc.AuditionLineAsync(ch.Guid, s2.Id, "Same sentence.");
            Assert.Null(auditioned.Error);
            Assert.Equal(["v-scoped"], engine.VoicesUsed);

            // RenderStop and RenderAgain execute locked cancellation cleanly
            Assert.True(rpc.RenderStop());
            Assert.True(rpc.RenderAgain());
        }
        finally
        {
            workspace.ExtensionsHost.VoiceEngines.Clear();
        }
    }

    // ── Bug 19: Per-book RenderRoot, stopped render skips packaging, packaging cancel, BackendHost dispose ──

    [Fact]
    public async Task AudiobookRpc_ScopesRenderRootPerBook_SkipsPackagingOnStop_AndHandlesPackagingCancel()
    {
        using var emptyWorkspace = new Workspace(PathIn("empty-settings"));
        using var emptyRpc = new AudiobookRpc(emptyWorkspace);
        Assert.Null(emptyRpc.RenderRoot());

        using var workspace = await OpenWorkspaceAsync("ab-rpc");
        var engine = new StubVoiceEngine();
        workspace.ExtensionsHost.VoiceEngines.Add(engine);
        try
        {
            var book1 = workspace.Projects.ActiveBook!;
            var book2 = await workspace.Projects.CreateBookAsync("Book Two");

            var encoder = new ControlledEncoder();
            using var rpc = new AudiobookRpc(
                workspace,
                new AudiobookPackager(encoder),
                new NarrationSpeedLog(PathIn("ab-speed")));

            var root1 = rpc.RenderRoot();
            Assert.NotNull(root1);
            Assert.EndsWith(book1.Id, root1);

            await workspace.Projects.SwitchBookAsync(book2.Id);
            var root2 = rpc.RenderRoot();
            Assert.NotNull(root2);
            Assert.NotEqual(root1, root2);
            Assert.EndsWith(book2.Id, root2);

            // Blank and non-alphanumeric book ids fall back to baseDir safely
            var origId = book2.Id;
            book2.Id = "";
            Assert.Equal(Path.GetDirectoryName(root2), rpc.RenderRoot());
            book2.Id = "!!!";
            Assert.Equal(Path.GetDirectoryName(root2), rpc.RenderRoot());
            book2.Id = origId;

            // Prepare chapter and narrator cast
            var ch = await workspace.Projects.CreateChapterAsync("Ch 1");
            var sc = await workspace.Projects.CreateSceneAsync(ch.Guid, "S1");
            await workspace.WriteSceneAsync(ch.Guid, sc.Id, "<p>Hello listener.</p>", "Hello listener.");
            var voiceStore = new VoiceStore(workspace.Projects, workspace.FileService);
            await voiceStore.SaveAsync(
                new DesignedVoice("narrator", "Narrator", "", StubVoiceEngine.Id, "wav", 24000, DateTime.UtcNow.ToString("O")),
                [1, 2, 3]);
            var cast = new VoiceCast(workspace.Projects, workspace.FileService);
            var sheet = await cast.ReadAsync();
            sheet.NarratorVoiceId = "narrator";
            await cast.WriteAsync(sheet);

            // 1. Stop during rendering -> phase becomes "stopped", packager encoder NEVER runs
            engine.Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await rpc.StartAsync("M4b", PathIn("stopped.m4b"));
            await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            rpc.Stop();
            engine.Hold.TrySetResult();
            await WaitUntilAsync(() => rpc.Status().Phase == "stopped");
            Assert.Equal(0, encoder.RunCount);

            // 2. Stop during packaging -> OperationCanceledException caught -> phase becomes "stopped"
            engine.Started = null;
            engine.Hold = null;
            encoder.Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            encoder.CancelOnToken = true;
            await rpc.StartAsync("M4b", PathIn("cancel-pack.m4b"), fromScratch: true);
            await encoder.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            rpc.Stop();
            await WaitUntilAsync(() => rpc.Status().Phase == "stopped");
        }
        finally
        {
            workspace.ExtensionsHost.VoiceEngines.Clear();
        }
    }

    [Fact]
    public async Task BackendHost_DisposesAudiobookRpc_InDisposeAndDisposeAsync()
    {
        var (s1, c1) = FullDuplexStream.CreatePair();
        using (var host1 = new BackendHost(PathIn("host1-settings")))
        {
            host1.Attach(s1, s1);
            c1.Dispose();
        }

        var (s2, c2) = FullDuplexStream.CreatePair();
        await using (var host2 = new BackendHost(PathIn("host2-settings")))
        {
            host2.Attach(s2, s2);
            c2.Dispose();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out waiting for condition.");
            await Task.Delay(15);
        }
    }

    private sealed class FailOnSceneWriteFileService(IFileService inner) : IFileService
    {
        public bool FailNovalistWrites { get; set; }

        public Task<string> ReadTextAsync(string path) => inner.ReadTextAsync(path);
        public Task WriteTextAsync(string path, string content)
            => FailNovalistWrites && path.EndsWith(".novalist", StringComparison.OrdinalIgnoreCase)
                ? throw new IOException("Simulated scene write failure")
                : inner.WriteTextAsync(path, content);
        public Task<byte[]> ReadBytesAsync(string path) => inner.ReadBytesAsync(path);
        public Task WriteBytesAsync(string path, byte[] bytes) => inner.WriteBytesAsync(path, bytes);
        public Task<bool> ExistsAsync(string path) => inner.ExistsAsync(path);
        public Task<bool> DirectoryExistsAsync(string path) => inner.DirectoryExistsAsync(path);
        public Task CreateDirectoryAsync(string path) => inner.CreateDirectoryAsync(path);
        public Task<IReadOnlyList<string>> GetFilesAsync(string directory, string pattern = "*", bool recursive = false)
            => inner.GetFilesAsync(directory, pattern, recursive);
        public Task<IReadOnlyList<string>> GetDirectoriesAsync(string directory) => inner.GetDirectoriesAsync(directory);
        public Task DeleteFileAsync(string path) => inner.DeleteFileAsync(path);
        public Task DeleteDirectoryAsync(string path, bool recursive = true) => inner.DeleteDirectoryAsync(path, recursive);
        public Task MoveFileAsync(string oldPath, string newPath) => inner.MoveFileAsync(oldPath, newPath);
        public Task MoveDirectoryAsync(string oldPath, string newPath) => inner.MoveDirectoryAsync(oldPath, newPath);
        public Task<long> GetFileSizeAsync(string path) => inner.GetFileSizeAsync(path);
        public Task<DateTime> GetLastWriteTimeUtcAsync(string path) => inner.GetLastWriteTimeUtcAsync(path);
        public string CombinePath(params string[] parts) => inner.CombinePath(parts);
        public string GetFileName(string path) => inner.GetFileName(path);
        public string GetFileNameWithoutExtension(string path) => inner.GetFileNameWithoutExtension(path);
        public string GetDirectoryName(string path) => inner.GetDirectoryName(path);
    }

    private sealed class StubVoiceEngine : IExtension, IVoiceEngineContributor
    {
        public const string Id = "com.example.wave6-stub";
        string IExtension.Id => Id;
        public string DisplayName => "Wave6 Stub";
        public string Description => "Stub engine.";
        public string Version => "1.0";
        public string Author => "Tests";
        public void Initialize(IHostServices host) { }
        public void Shutdown() { }

        public string EngineId => Id;
        public string EngineName => "Wave6 Stub";
        public VoiceEngineFeatures Features => VoiceEngineFeatures.None;
        public List<string> VoicesUsed { get; } = [];
        public TaskCompletionSource? Started { get; set; }
        public TaskCompletionSource? Hold { get; set; }

        public Task<VoiceEngineStatus> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new VoiceEngineStatus { IsReady = true });

        public Task PrepareAsync(IProgress<VoiceEnginePrepare>? progress = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<VoiceDesignResult> DesignVoiceAsync(VoiceBrief brief, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<NarrationClip> RenderAsync(
            NarrationRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var hold = Hold;
            Started?.TrySetResult();
            if (hold != null)
                await hold.Task;

            var shape = new WaveFormat(24000, 1, 16);
            foreach (var segment in request.Segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                VoicesUsed.Add(segment.VoiceId);
                yield return new NarrationClip
                {
                    Key = segment.Key,
                    Audio = WaveAudio.Write(shape, WaveAudio.Silence(shape, 100)),
                    AudioFormat = "wav",
                    SampleRate = 24000,
                    DurationMs = 100
                };
            }
        }

        public Task ForgetVoiceAsync(string voiceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ControlledEncoder : IMediaEncoder
    {
        public int RunCount { get; private set; }
        public TaskCompletionSource? Entered { get; set; }
        public bool CancelOnToken { get; set; }

        public Task<bool> AvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public async Task<(int ExitCode, string Output)> RunAsync(
            IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
        {
            RunCount++;
            Entered?.TrySetResult();
            if (CancelOnToken)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return (0, string.Empty);
        }
    }
}
