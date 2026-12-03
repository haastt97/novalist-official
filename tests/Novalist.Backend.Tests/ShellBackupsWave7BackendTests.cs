using System.Text.Json;
using Novalist.Backend;
using Novalist.Backend.Rpc;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed class ShellBackupsWave7BackendTests : IDisposable
{
    private readonly string _root;

    public ShellBackupsWave7BackendTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nl-wave7-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => TestHelpers.TempDir.ForceDelete(_root);

    private static Dictionary<string, JsonElement> Patch(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static void RunGit(string workingDir, string args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git", args)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = System.Diagnostics.Process.Start(psi)!;
        process.WaitForExit();
    }

    [Theory]
    [InlineData("git/switchBranch")]
    [InlineData("git/pull")]
    [InlineData("git/discard")]
    public void WorkspaceCoordinator_MarksGitWorkingTreeMutationsAsChangingWorkspace(string method)
        => Assert.True(WorkspaceCoordinator.ChangesWorkspace(method));

    [Fact]
    public async Task SettingsRpc_PersistsAndClampsIntegerBackupSettingsAndGithubToken()
    {
        var settingsDir = Path.Combine(_root, "settings");
        using var workspace = new Workspace(settingsDir);
        var rpc = new SettingsRpc(workspace);

        var updated = await rpc.UpdateGlobalAsync(Patch(
            """{"backupIntervalMinutes":45,"backupRetentionCount":12,"githubToken":"tok-abc","checkForUpdates":false,"checkForExtensionUpdates":false}"""));
        var global = updated.GetProperty("global");
        Assert.Equal(45, global.GetProperty("backupIntervalMinutes").GetInt32());
        Assert.Equal(12, global.GetProperty("backupRetentionCount").GetInt32());
        Assert.Equal("tok-abc", global.GetProperty("githubToken").GetString());
        Assert.False(global.GetProperty("checkForUpdates").GetBoolean());
        Assert.False(global.GetProperty("checkForExtensionUpdates").GetBoolean());

        // Bounds clamping: zero disables interval, positive below min clamps to 5, above max clamps to 1440; retention clamps to [1, 100].
        var clampedLow = (await rpc.UpdateGlobalAsync(Patch(
            """{"backupIntervalMinutes":2,"backupRetentionCount":0}"""))).GetProperty("global");
        Assert.Equal(5, clampedLow.GetProperty("backupIntervalMinutes").GetInt32());
        Assert.Equal(1, clampedLow.GetProperty("backupRetentionCount").GetInt32());

        var clampedHigh = (await rpc.UpdateGlobalAsync(Patch(
            """{"backupIntervalMinutes":9999,"backupRetentionCount":500}"""))).GetProperty("global");
        Assert.Equal(1440, clampedHigh.GetProperty("backupIntervalMinutes").GetInt32());
        Assert.Equal(100, clampedHigh.GetProperty("backupRetentionCount").GetInt32());

        var disabledInterval = (await rpc.UpdateGlobalAsync(Patch(
            """{"backupIntervalMinutes":0,"githubToken":null}"""))).GetProperty("global");
        Assert.Equal(0, disabledInterval.GetProperty("backupIntervalMinutes").GetInt32());
        Assert.Equal(JsonValueKind.Null, disabledInterval.GetProperty("githubToken").ValueKind);

        using var reopened = new Workspace(settingsDir);
        var saved = (await new SettingsRpc(reopened).GetAsync()).GetProperty("global");
        Assert.Equal(0, saved.GetProperty("backupIntervalMinutes").GetInt32());
        Assert.Equal(100, saved.GetProperty("backupRetentionCount").GetInt32());
    }

    [Fact]
    public async Task GitRpc_SwitchBranchAndDiscard_CoordinateAndReloadWorkspace()
    {
        var workRoot = Path.Combine(_root, "git-switch");
        Directory.CreateDirectory(workRoot);
        using var workspace = new Workspace(Path.Combine(workRoot, "settings"));
        await workspace.Projects.CreateProjectAsync(workRoot, "GitReload", "Book");
        await workspace.OpenProjectAsync(workspace.Projects.ProjectRoot!);
        var projectRoot = workspace.Projects.ProjectRoot!;

        RunGit(projectRoot, "init");
        RunGit(projectRoot, "config user.email test@example.org");
        RunGit(projectRoot, "config user.name Tester");

        using var gate = new SemaphoreSlim(1, 1);
        var coordinator = new WorkspaceCoordinator(workspace, gate);
        var events = new List<string>();
        coordinator.Notify = (method, payload) =>
        {
            events.Add(method);
            var json = JsonSerializer.SerializeToElement(payload);
            var token = json.GetProperty("token").GetString()!;
            if (method == "workspace/prepare") coordinator.Prepared(token, saved: true, error: null);
            else if (method == "workspace/changed") coordinator.Applied(token);
            return Task.CompletedTask;
        };
        // Register a client so the coordinator runs a full prepare/changed transaction.
        coordinator.Validate(new WorkspaceRequestIdentity("1", 0, null), "system/ping");
        workspace.Coordinator = coordinator;

        var rpc = new GitRpc(workspace);
        var initial = (await rpc.StatusAsync())!.ChangedFiles.Select(f => f.RelativePath).ToArray();
        Assert.Null(await rpc.CommitAsync(initial, "Initial project"));

        // Create branch and add a chapter only on the new branch.
        Assert.Null(await rpc.CreateBranchAsync("feature"));
        var featureChapter = await workspace.Projects.CreateChapterAsync("Feature Only");
        var featureFiles = (await rpc.StatusAsync())!.ChangedFiles.Select(f => f.RelativePath).ToArray();
        Assert.Null(await rpc.CommitAsync(featureFiles, "Add feature chapter"));
        Assert.Contains(workspace.Projects.ActiveBook!.Chapters, c => c.Guid == featureChapter.Guid);

        // Switching back to original branch must coordinate and reload workspace so Feature Only disappears from memory.
        var originalBranch = (await rpc.BranchesAsync()).First(b => !b.IsCurrent).Name;
        events.Clear();
        Assert.Null(await rpc.SwitchBranchAsync(originalBranch));
        Assert.Contains("workspace/prepare", events);
        Assert.Contains("workspace/changed", events);
        Assert.True(coordinator.Epoch >= 1);
        Assert.DoesNotContain(workspace.Projects.ActiveBook!.Chapters, c => c.Guid == featureChapter.Guid);

        // Modify a tracked file by adding a chapter, then discard: workspace reloads cleanly.
        var tempChapter = await workspace.Projects.CreateChapterAsync("Discard Me");
        Assert.Contains(workspace.Projects.ActiveBook!.Chapters, c => c.Guid == tempChapter.Guid);
        var dirty = (await rpc.StatusAsync())!.ChangedFiles.Select(f => f.RelativePath).ToArray();
        Assert.Null(await rpc.DiscardAsync(dirty));
        Assert.DoesNotContain(workspace.Projects.ActiveBook!.Chapters, c => c.Guid == tempChapter.Guid);
    }

    [Fact]
    public async Task GitRpc_PullReloadsWorkspaceFromRemote()
    {
        var workRoot = Path.Combine(_root, "git-pull");
        var remoteDir = Path.Combine(workRoot, "remote.git");
        var localParent = Path.Combine(workRoot, "local");
        var peerDir = Path.Combine(workRoot, "peer");
        Directory.CreateDirectory(remoteDir);
        Directory.CreateDirectory(localParent);
        RunGit(remoteDir, "init --bare");

        using var workspace = new Workspace(Path.Combine(workRoot, "settings"));
        await workspace.Projects.CreateProjectAsync(localParent, "PullNovel", "Book");
        await workspace.OpenProjectAsync(workspace.Projects.ProjectRoot!);
        var projectRoot = workspace.Projects.ProjectRoot!;

        RunGit(projectRoot, "init");
        RunGit(projectRoot, "config user.email test@example.org");
        RunGit(projectRoot, "config user.name Tester");
        var rpc = new GitRpc(workspace);
        var initial = (await rpc.StatusAsync())!.ChangedFiles.Select(f => f.RelativePath).ToArray();
        Assert.Null(await rpc.CommitAsync(initial, "Initial"));
        var branch = (await rpc.BranchesAsync()).First(b => b.IsCurrent).Name;
        RunGit(projectRoot, $"remote add origin \"{remoteDir}\"");
        RunGit(projectRoot, $"push -u origin {branch}");

        // Clone into a peer workspace, add a chapter, and push to origin.
        RunGit(workRoot, $"clone -b {branch} \"{remoteDir}\" \"{peerDir}\"");
        RunGit(peerDir, "config user.email peer@example.org");
        RunGit(peerDir, "config user.name Peer");
        using var peerWorkspace = new Workspace(Path.Combine(workRoot, "peer-settings"));
        await peerWorkspace.OpenProjectAsync(peerDir);
        var pulledChapter = await peerWorkspace.Projects.CreateChapterAsync("From Remote");
        RunGit(peerDir, "add -A");
        RunGit(peerDir, "commit -m \"Remote chapter\"");
        RunGit(peerDir, $"push origin {branch}");

        // Local workspace does not yet have the remote chapter; git/pull must pull and reload it.
        Assert.DoesNotContain(workspace.Projects.ActiveBook!.Chapters, c => c.Guid == pulledChapter.Guid);
        Assert.Null(await rpc.PullAsync());
        Assert.Contains(workspace.Projects.ActiveBook!.Chapters, c => c.Guid == pulledChapter.Guid);
    }
}
