using Novalist.Backend.Extensions;
using Novalist.Backend.Rpc;
using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Sdk.Hooks;
using Novalist.Sdk.Models.Narration;
using Novalist.Sdk.Models.Wizards;
using NSubstitute;
using Xunit;

namespace Novalist.Backend.Tests;

[Collection("BackendStatics")]
public sealed class SecurityPrivacyConcurrencyTests : IDisposable
{
    private readonly string _root;

    public SecurityPrivacyConcurrencyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nl-sec-be-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Log.EnableFileLogging(false);
        Log.SetSinkOverride(null);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void WikiRpc_SafeEntityType_RedactsCustomTypeKeys()
    {
        Assert.Equal("character", WikiRpc.SafeEntityType("character"));
        Assert.Equal("location", WikiRpc.SafeEntityType("location"));
        Assert.Equal("item", WikiRpc.SafeEntityType("item"));
        Assert.Equal("lore", WikiRpc.SafeEntityType("lore"));
        Assert.Equal("custom", WikiRpc.SafeEntityType("secret_bloodline_orders"));
    }

    [Fact]
    public async Task HostServices_RunWizardAsync_RedactsCustomEntityWizardIdInDiagnosticLog()
    {
        Log.SetSinkOverride(new LogFileSink(Path.Combine(_root, "logs")));
        Log.EnableFileLogging(true);
        var workspace = new Workspace(Path.Combine(_root, "settings"));
        var host = new HostServices(workspace.FileService, workspace.Projects, new EntityService(workspace.Projects), workspace.Settings);
        host.WizardLauncher = (_, _) => Task.FromResult<WizardResult?>(new WizardResult { Completed = true });

        var def = new WizardDefinition
        {
            Id = "entity.custom.secret_bloodline_orders.guided",
            OnCompleted = _ => throw new InvalidOperationException("boom")
        };
        await host.RunWizardAsync(def);

        var content = DiagnosticLogSnapshot.Read(Log.CurrentLogPath);
        Assert.Contains("wizard entity.custom completion threw InvalidOperationException", content);
        Assert.DoesNotContain("secret_bloodline_orders", content);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("dir")]
    public async Task ExtensionManager_InstallFromFolder_RejectsSymlinks(string kind)
    {
        var settingsDir = Path.Combine(_root, "settings");
        var extDir = Path.Combine(_root, "extensions");
        var srcDir = Path.Combine(_root, "src-ext");
        var outsideDir = Path.Combine(_root, "outside");
        Directory.CreateDirectory(settingsDir);
        Directory.CreateDirectory(extDir);
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "secret.txt"), "top-secret");
        File.WriteAllText(
            Path.Combine(srcDir, "extension.json"),
            """{"id":"test.symlink","name":"Test","version":"1.0.0","apiVersion":13,"entry":"none.dll"}""");

        var linkPath = Path.Combine(srcDir, kind == "file" ? "leak.txt" : "leakdir");
        if (kind == "file")
            File.CreateSymbolicLink(linkPath, Path.Combine(outsideDir, "secret.txt"));
        else
            Directory.CreateSymbolicLink(linkPath, outsideDir);

        try
        {
            var workspace = new Workspace(settingsDir);
            var host = new HostServices(workspace.FileService, workspace.Projects, new EntityService(workspace.Projects), workspace.Settings);
            var loader = new ExtensionLoader(extDir);
            var mgr = new ExtensionManager(workspace.Settings, host, loader);

            await Assert.ThrowsAsync<IOException>(() => mgr.InstallFromFolderAsync(srcDir));
        }
        finally
        {
            if (kind == "file") File.Delete(linkPath);
            else Directory.Delete(linkPath);
        }
    }

    [Fact]
    public async Task VoiceEngineRpc_KeepVoiceAsync_RefusesStaleBookCandidate()
    {
        var settingsDir = Path.Combine(_root, "settings");
        var workspace = new Workspace(settingsDir);
        await workspace.Projects.CreateProjectAsync(_root, "BookOne", "Author");
        var proj1 = workspace.Projects.ProjectRoot!;
        await workspace.Projects.CreateProjectAsync(_root, "BookTwo", "Author");
        var proj2 = workspace.Projects.ProjectRoot!;
        await workspace.OpenProjectAsync(proj1);

        var engine = Substitute.For<IVoiceEngineContributor>();
        engine.EngineId.Returns("test-engine");
        engine.Features.Returns(VoiceEngineFeatures.DesignFromDescription);
        engine.DesignVoiceAsync(Arg.Any<VoiceBrief>(), Arg.Any<CancellationToken>())
            .Returns(new VoiceDesignResult
            {
                VoiceId = "narrator-test-engine",
                ReferenceAudio = [1, 2, 3, 4],
                AudioFormat = "wav",
                SampleRate = 24000
            });
        workspace.ExtensionsHost.VoiceEngines.Add(engine);

        var rpc = new VoiceEngineRpc(workspace, new NarrationClipCache(Path.Combine(_root, "clips")));
        var offered = await rpc.DesignNarratorAsync("test-engine", "Warm steady narrator");
        Assert.Null(offered.Error);

        // Switch project before clicking Keep Voice.
        await workspace.OpenProjectAsync(proj2);
        var kept = await rpc.KeepVoiceAsync();
        Assert.False(kept);
        Assert.Empty(await rpc.VoicesAsync());
    }

    [Fact]
    public void AudiobookEstimate_IsNotReentrant()
    {
        Assert.False(SerialDispatchJsonRpc.IsReentrant("audiobook/estimate"));
    }
}
