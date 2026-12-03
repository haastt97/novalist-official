using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class MobileStorageWave10Tests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FileService _files = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task BackupStorageAdoptsRelocatedContainerFolderByStableProjectId()
    {
        var oldContainer = _dir.Combine("container-old", "Documents");
        var newContainer = _dir.Combine("container-new", "Documents");
        var backups = _dir.Combine("backups", "Novel");

        var project = new ProjectService(_files);
        await project.CreateProjectAsync(oldContainer, "Novel", "Book");
        var oldRoot = project.ProjectRoot!;
        var projectId = project.CurrentProject!.Id;

        var storage = new BackupStorage(_files);
        var originalFolder = await storage.ResolveAsync(oldRoot, backups);
        Assert.Equal(backups, originalFolder);
        Assert.Equal(projectId, File.ReadAllText(Path.Combine(originalFolder, BackupStorage.ProjectIdFileName)));
        File.WriteAllText(Path.Combine(originalFolder, "20260101-120000-manual.zip"), "archive");

        Directory.CreateDirectory(newContainer);
        var newRoot = Path.Combine(newContainer, "Novel");
        Directory.Move(oldRoot, newRoot);

        var adoptedFolder = await storage.ResolveAsync(newRoot, backups);
        Assert.Equal(originalFolder, adoptedFolder);
        Assert.True(File.Exists(Path.Combine(adoptedFolder, "20260101-120000-manual.zip")));
        var expectedOwner = OperatingSystem.IsWindows() ? newRoot.ToUpperInvariant() : newRoot;
        Assert.Equal(expectedOwner, File.ReadAllText(Path.Combine(adoptedFolder, BackupStorage.OwnerFileName)));
    }

    [Fact]
    public async Task BackupStorageAdoptsRelocatedHashedSubdirectoryAndIgnoresLiveCopiesWithSameId()
    {
        var firstParent = _dir.Combine("first");
        var secondParent = _dir.Combine("second");
        var movedParent = _dir.Combine("moved");
        var backups = _dir.Combine("backups", "Novel");

        var first = new ProjectService(_files);
        await first.CreateProjectAsync(firstParent, "Novel", "Book");
        var second = new ProjectService(_files);
        await second.CreateProjectAsync(secondParent, "Novel", "Book");
        second.CurrentProject!.Id = first.CurrentProject!.Id;
        await second.SaveProjectAsync();

        var storage = new BackupStorage(_files);
        var firstBackup = await storage.ResolveAsync(first.ProjectRoot!, backups);
        var secondBackup = await storage.ResolveAsync(second.ProjectRoot!, backups);
        Assert.Equal(backups, firstBackup);
        Assert.NotEqual(firstBackup, secondBackup);

        // Relocate the second project (which lives in a hashed subdirectory):
        // its old path is gone, while the first project still exists at first.ProjectRoot.
        Directory.CreateDirectory(movedParent);
        var relocatedSecond = Path.Combine(movedParent, "Novel");
        Directory.Move(second.ProjectRoot!, relocatedSecond);

        var adopted = await storage.ResolveAsync(relocatedSecond, backups);
        Assert.Equal(secondBackup, adopted);
        Assert.Equal(firstBackup, await storage.ResolveAsync(first.ProjectRoot!, backups));
    }

    [Fact]
    public async Task BackupStorageHandlesMissingInvalidOrBlankProjectManifestIdsAndIncompleteMarkers()
    {
        var noManifest = _dir.Combine("no-manifest");
        Directory.CreateDirectory(noManifest);
        var storage = new BackupStorage(_files);
        var noManifestBackup = await storage.ResolveAsync(noManifest, _dir.Combine("backups-none"));
        Assert.False(File.Exists(Path.Combine(noManifestBackup, BackupStorage.ProjectIdFileName)));

        var corruptRoot = _dir.Combine("corrupt-manifest");
        Directory.CreateDirectory(Path.Combine(corruptRoot, ".novalist"));
        File.WriteAllText(Path.Combine(corruptRoot, ".novalist", "project.json"), "{invalid json");
        var corruptBackup = await storage.ResolveAsync(corruptRoot, _dir.Combine("backups-corrupt"));
        Assert.False(File.Exists(Path.Combine(corruptBackup, BackupStorage.ProjectIdFileName)));

        var blankIdRoot = _dir.Combine("blank-id");
        Directory.CreateDirectory(Path.Combine(blankIdRoot, ".novalist"));
        File.WriteAllText(Path.Combine(blankIdRoot, ".novalist", "project.json"), """{"id":"  "}""");
        var blankBackup = await storage.ResolveAsync(blankIdRoot, _dir.Combine("backups-blank"));
        Assert.False(File.Exists(Path.Combine(blankBackup, BackupStorage.ProjectIdFileName)));

        // A folder with a matching project ID marker but no owner marker must not be adopted.
        var project = new ProjectService(_files);
        await project.CreateProjectAsync(_dir.Combine("valid"), "Novel", "Book");
        var orphaned = _dir.Combine("backups-orphaned");
        Directory.CreateDirectory(orphaned);
        File.WriteAllText(Path.Combine(orphaned, BackupStorage.ProjectIdFileName), project.CurrentProject!.Id);

        var resolved = await storage.ResolveAsync(project.ProjectRoot!, orphaned);
        Assert.NotEqual(orphaned, resolved);
    }
}
