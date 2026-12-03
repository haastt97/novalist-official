using System.Net;
using System.Text;
using NSubstitute;
using Novalist.Backend;
using Novalist.Backend.Extensions;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Backend.Tests;

[Collection("BackendStatics")]
public sealed class MapsStyleDialogueWave8BackendTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task LibraryRpc_CatalogMatchesWorldBibleImagesAndLegacyBackslashKeys()
    {
        var projectDir = _dir.Combine("proj");
        Directory.CreateDirectory(projectDir);
        using var workspace = new Workspace(_dir.Combine("settings"));
        await workspace.Projects.CreateProjectAsync(projectDir, "Wave8", "Book1");
        await workspace.OpenProjectAsync(workspace.Projects.ProjectRoot!);
        var rpc = new LibraryRpc(workspace);

        var wbImages = Path.Combine(workspace.Projects.WorldBibleRoot!, "Images");
        Directory.CreateDirectory(wbImages);
        await File.WriteAllBytesAsync(Path.Combine(wbImages, "crest.png"), [137, 80, 78, 71]);

        // Seed gallery.json with a legacy Windows backslash key to verify normalization on read.
        var novalistDir = Path.Combine(workspace.Projects.ProjectRoot!, ".novalist");
        Directory.CreateDirectory(novalistDir);
        await File.WriteAllTextAsync(
            Path.Combine(novalistDir, "gallery.json"),
            """{"entries":[{"path":"World Bible\\Images\\crest.png","collection":"Heraldry","tags":["royal"]}]}""");

        var catalog = await rpc.CatalogAsync();
        var item = Assert.Single(catalog.Images);
        Assert.Equal("World Bible/Images/crest.png", item.Path);
        Assert.Equal("Heraldry", item.Collection);
        Assert.Equal(["royal"], item.Tags);

        // Re-filing through RPC keeps forward slashes and remains discoverable.
        var updated = await rpc.SetCollectionAsync(item.Path, "Maps");
        var refetched = Assert.Single(updated.Images);
        Assert.Equal("Maps", refetched.Collection);
        Assert.DoesNotContain('\\', refetched.Path);
    }

    [Fact]
    public async Task ExtensionStoreRpc_CheckUpdates_RespectsDisabledByEnvironmentWithoutNetwork()
    {
        var extDir = _dir.Combine("ext");
        Directory.CreateDirectory(extDir);
        var requests = 0;
        using var http = new HttpClient(new CountingHandler(() =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            };
        }));
        using var workspace = new Workspace(_dir.Combine("settings"))
        {
            ExtensionsLoaderOverride = new ExtensionLoader(extDir)
        };
        await workspace.Settings.LoadAsync();
        var rpc = new ExtensionStoreRpc(workspace, http, _dir.Combine("dl"));

        var previous = Environment.GetEnvironmentVariable("NOVALIST_EXTENSIONS_DISABLED");
        try
        {
            Environment.SetEnvironmentVariable("NOVALIST_EXTENSIONS_DISABLED", "1");
            var updates = await rpc.CheckUpdatesAsync();

            Assert.Empty(updates);
            Assert.Equal(0, requests);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NOVALIST_EXTENSIONS_DISABLED", previous);
        }
    }

    [Fact]
    public async Task HostServicesArchive_ReadsOtherDraftWithoutMutatingSharedActiveDraftId()
    {
        var projDir = _dir.Combine("archive-proj");
        Directory.CreateDirectory(projDir);
        var file = new FileService();
        var proj = new ProjectService(file);
        await proj.CreateProjectAsync(projDir, "ArchiveTest", "Book");

        var chapter = await proj.CreateChapterAsync("Chapter One");
        var scene = await proj.CreateSceneAsync(chapter.Guid, "Opening");
        await proj.WriteSceneContentAsync(chapter, scene, "<p>First draft words.</p>");
        var firstDraftId = proj.ActiveBook!.ActiveDraftId!;

        var secondDraftId = (await proj.CreateDraftAsync("Second Draft", firstDraftId)).Id;
        await proj.SwitchDraftAsync(secondDraftId);
        await proj.WriteSceneContentAsync(chapter, scene, "<p>Second draft words.</p>");

        var thirdDraftId = (await proj.CreateDraftAsync("Third Draft", secondDraftId)).Id;
        await proj.SwitchDraftAsync(thirdDraftId);
        await proj.WriteSceneContentAsync(chapter, scene, "<p>Third draft words.</p>");

        // Switch back to third draft as the active draft and observe ActiveDraftId during concurrent reads.
        var activeBook = proj.ActiveBook!;
        Assert.Equal(thirdDraftId, activeBook.ActiveDraftId);

        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings());
        settings.SaveAsync().Returns(Task.CompletedTask);
        var host = new HostServices(file, proj, new EntityService(proj), settings, null, new SceneEditingState());

        var readFirst = host.ArchiveService.ReadSceneOfDraftAsync(firstDraftId, chapter.Guid, scene.Id);
        var readSecond = host.ArchiveService.ReadSceneOfDraftAsync(secondDraftId, chapter.Guid, scene.Id);
        var chaptersFirst = host.ArchiveService.GetChaptersOfDraftAsync(firstDraftId);

        // Shared BookData.ActiveDraftId must never change while other drafts are being read.
        Assert.Equal(thirdDraftId, activeBook.ActiveDraftId);

        var firstText = await readFirst;
        var secondText = await readSecond;
        var chapters = await chaptersFirst;

        Assert.Equal(thirdDraftId, activeBook.ActiveDraftId);
        Assert.Contains("First draft words.", firstText);
        Assert.Contains("Second draft words.", secondText);
        Assert.Contains(chapters, c => c.Guid == chapter.Guid);
    }

    private sealed class CountingHandler(Func<HttpResponseMessage> factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(factory());
    }
}
