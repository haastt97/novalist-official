using System.IO.Compression;
using NSubstitute;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class ShellBackupsWave7Tests
{
    private sealed class StubSettings : ISettingsService
    {
        public AppSettings Settings { get; } = new();
        public IEffectiveSettings Effective => Settings;
        public void SetActiveOverrides(SettingsOverrides? overrides) { }
        public Task LoadAsync() => Task.CompletedTask;
        public Task SaveAsync() => Task.CompletedTask;
        public void AddRecentProject(string name, string path, string coverImagePath = "") { }
        public void RemoveRecentProject(string path) { }
        public void RelocateRecentProject(string oldPath, string newPath) { }
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public async Task BackupService_ForwardSlashFolder_ListsPrunesRestoresAndDeletesBackups()
    {
        using var temp = new TempDir();
        var projectDir = temp.Combine("MyNovel");
        WriteFile(Path.Combine(projectDir, ".novalist", "project.json"),
            "{\"name\":\"MyNovel\",\"books\":[{\"name\":\"One\"}]}");
        WriteFile(Path.Combine(projectDir, "One", "scene.novalist"), "<p>Original</p>");

        var project = Substitute.For<IProjectService>();
        project.ProjectRoot.Returns(projectDir);
        var files = new FileService();
        var archive = new ArchiveService();
        var settings = new StubSettings();
        // Forward slashes on Windows previously failed exact directory equality against Path.GetDirectoryName.
        settings.Settings.BackupFolder = temp.Combine("Backups").Replace('\\', '/');
        settings.Settings.BackupRetentionCount = 5;

        var sut = new BackupService(project, files, archive, settings);
        var first = await sut.CreateAsync("manual");
        Assert.NotNull(first);

        var listed = await sut.ListAsync();
        Assert.Single(listed);
        Assert.Equal(first!.Id, listed[0].Id);

        WriteFile(Path.Combine(projectDir, "One", "scene.novalist"), "<p>Changed</p>");
        Assert.True(await sut.RestoreAsync(first.Id));
        Assert.Equal("<p>Original</p>", File.ReadAllText(Path.Combine(projectDir, "One", "scene.novalist")));

        var folder = sut.GetBackupFolder()!;
        WriteFile(Path.Combine(folder, "20200101-100000-manual.zip"), "stale");
        settings.Settings.BackupRetentionCount = 1;
        await sut.PruneAsync();
        var afterPrune = await sut.ListAsync();
        var surviving = Assert.Single(afterPrune);
        Assert.NotEqual("20200101-100000-manual", surviving.Id);

        Assert.True(await sut.DeleteAsync(surviving.Id));
        Assert.Empty(await sut.ListAsync());
    }

    [Fact]
    public async Task BackupService_ListFolder_SkipsBareFilenamesNestedPathsAndNonZipFiles()
    {
        using var temp = new TempDir();
        var projectDir = temp.Combine("Novel");
        var backupRoot = temp.Combine("Backups");
        var expectedFolder = Path.Combine(backupRoot, "Novel");
        Directory.CreateDirectory(expectedFolder);

        var project = Substitute.For<IProjectService>();
        project.ProjectRoot.Returns(projectDir);
        var realFiles = new FileService();
        var owner = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDir));
        if (OperatingSystem.IsWindows()) owner = owner.ToUpperInvariant();
        await realFiles.WriteTextAsync(Path.Combine(expectedFolder, BackupStorage.OwnerFileName), owner);

        var validZip = Path.Combine(expectedFolder, "20260101-120000-manual.zip");
        await realFiles.WriteTextAsync(validZip, "zip");

        var stubFiles = Substitute.For<IFileService>();
        stubFiles.CombinePath(Arg.Any<string[]>()).Returns(call => Path.Combine(call.Arg<string[]>()));
        stubFiles.GetFileName(Arg.Any<string>()).Returns(call => Path.GetFileName(call.Arg<string>()));
        stubFiles.GetFileNameWithoutExtension(Arg.Any<string>()).Returns(call => Path.GetFileNameWithoutExtension(call.Arg<string>()));
        stubFiles.GetDirectoryName(Arg.Any<string>()).Returns(call => Path.GetDirectoryName(call.Arg<string>()) ?? string.Empty);
        stubFiles.GetDirectoriesAsync(Arg.Any<string>()).Returns(Task.FromResult<IReadOnlyList<string>>([]));
        stubFiles.DirectoryExistsAsync(Arg.Any<string>()).Returns(call => Task.FromResult(Directory.Exists(call.Arg<string>())));
        stubFiles.ExistsAsync(Arg.Any<string>()).Returns(call => Task.FromResult(File.Exists(call.Arg<string>())));
        stubFiles.ReadTextAsync(Arg.Any<string>()).Returns(call => File.ReadAllTextAsync(call.Arg<string>()));
        stubFiles.GetFileSizeAsync(Arg.Any<string>()).Returns(Task.FromResult(3L));
        stubFiles.GetFilesAsync(Arg.Any<string>(), "*.zip", false).Returns(Task.FromResult<IReadOnlyList<string>>([
            "20260101-120000-bare.zip",
            Path.Combine(expectedFolder, "nested", "20260101-120000-nested.zip"),
            Path.Combine(expectedFolder, "20260101-120000-notazip.txt"),
            validZip
        ]));

        var sut = new BackupService(project, stubFiles, new ArchiveService(), new StubSettings(), backupRoot);
        var listed = await sut.ListAsync();
        Assert.Single(listed);
        Assert.Equal("20260101-120000-manual", listed[0].Id);
    }

    [Fact]
    public async Task FileService_RetriesTransientUnauthorizedAccess_AndClearReadOnlyPreservesOtherAttributes()
    {
        using var temp = new TempDir();
        var missing = temp.Combine("missing.txt");
        FileService.ClearReadOnly(missing);

        var target = temp.Combine(".attrs.txt");
        WriteFile(target, "data");
        FileService.ClearReadOnly(target);
        File.SetAttributes(target, File.GetAttributes(target) | FileAttributes.ReadOnly | FileAttributes.Hidden);
        FileService.ClearReadOnly(target);
        var attrs = File.GetAttributes(target);
        Assert.False(attrs.HasFlag(FileAttributes.ReadOnly));
        Assert.True(attrs.HasFlag(FileAttributes.Hidden));

        Assert.True(FileService.IsTransientFileError(new UnauthorizedAccessException()));
        Assert.True(FileService.IsTransientFileError(new IOException("locked")));
        Assert.False(FileService.IsTransientFileError(new FileNotFoundException()));
        Assert.False(FileService.IsTransientFileError(new DirectoryNotFoundException()));
        Assert.False(FileService.IsTransientFileError(new InvalidOperationException()));

        var attempts = 0;
        var result = await FileService.RunWithFileGateAsync(target, () =>
        {
            attempts++;
            if (attempts < 3) throw new UnauthorizedAccessException("AV lock");
            return Task.FromResult("recovered");
        });
        Assert.Equal("recovered", result);
        Assert.Equal(3, attempts);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            FileService.RunWithFileGateAsync(target, () => Task.FromException<string>(new UnauthorizedAccessException("Denied"))));
    }

    [Fact]
    public async Task ArchiveService_SkipsTemporarySaveFiles_AndReadsConcurrentlySharedFiles()
    {
        using var temp = new TempDir();
        var source = temp.Combine("project");
        var scene = Path.Combine(source, "scene.novalist");
        WriteFile(scene, "<p>Body</p>");
        WriteFile(Path.Combine(source, ".novalist-save-deadbeef.tmp"), "in-flight save");
        WriteFile(Path.Combine(source, ".novalist-save-not-a-tmp.txt"), "regular file");

        using var sharedWriter = new FileStream(
            scene, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        var zipPath = temp.Combine("backup.zip");

        var count = await new ArchiveService().CreateFromDirectoryAsync(source, zipPath, []);

        Assert.Equal(2, count);
        using var zip = ZipFile.OpenRead(zipPath);
        Assert.Contains(zip.Entries, e => e.FullName == "scene.novalist");
        Assert.Contains(zip.Entries, e => e.FullName == ".novalist-save-not-a-tmp.txt");
        Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains(".tmp"));
    }

    [Fact]
    public async Task ArchiveService_RestoreProject_OverwritesAndDeletesReadOnlyFiles()
    {
        using var temp = new TempDir();
        var source = temp.Combine("source");
        WriteFile(Path.Combine(source, ".novalist", "project.json"),
            "{\"name\":\"Book\",\"books\":[{\"name\":\"One\"}]}");
        WriteFile(Path.Combine(source, "One", "scene.novalist"), "<p>Restored</p>");

        var zipPath = temp.Combine("backup.zip");
        var sut = new ArchiveService();
        await sut.CreateFromDirectoryAsync(source, zipPath, BackupService.ExcludedDirectories);

        var dest = temp.Combine("dest");
        var existingScene = Path.Combine(dest, "One", "scene.novalist");
        var staleReadOnly = Path.Combine(dest, "One", "stale.novalist");
        WriteFile(existingScene, "<p>Old</p>");
        WriteFile(staleReadOnly, "<p>Stale</p>");
        File.SetAttributes(existingScene, File.GetAttributes(existingScene) | FileAttributes.ReadOnly);
        File.SetAttributes(staleReadOnly, File.GetAttributes(staleReadOnly) | FileAttributes.ReadOnly);

        await sut.RestoreProjectAsync(zipPath, dest, replaceExisting: true);

        Assert.Equal("<p>Restored</p>", File.ReadAllText(existingScene));
        Assert.False(File.Exists(staleReadOnly));
    }

    [Fact]
    public async Task SnapshotService_RestoreClearsStoryDateAndDateRangeWhenCapturedEmptyOrNull()
    {
        var project = Substitute.For<IProjectService>();
        var files = new InMemoryFileService();
        project.ActiveBook.Returns(new BookData { SnapshotFolder = "Snapshots" });
        project.ActiveDraftRoot.Returns("/draft");
        var sut = new SnapshotService(project, files);
        var chapter = new ChapterData { Guid = "c1" };
        var scene = new SceneData { Id = "s1", Date = string.Empty, DateRange = null };
        project.ReadSceneContentAsync(chapter, scene).Returns("<p>Before date</p>");

        var undatedSnap = await sut.TakeAsync(chapter, scene, "Undated");

        scene.Date = "2026-05-01";
        scene.DateRange = new StoryDateRange { Start = "2026-05-01", End = "2026-05-03", Note = "Spring" };
        Assert.True(await sut.RestoreAsync(chapter, scene, undatedSnap.Id));
        Assert.Equal(string.Empty, scene.Date);
        Assert.Null(scene.DateRange);

        // Legacy snapshot with explicit null storyDate also clears both Date and DateRange.
        var explicitNullPath = Path.Combine("/draft", "Snapshots", scene.Id, "null-date.json");
        await files.WriteTextAsync(explicitNullPath,
            """{"id":"null-date","content":"<p>Old</p>","meta":{"storyDate":null}}""");
        scene.Date = "2026-06-01";
        scene.DateRange = new StoryDateRange { Start = "2026-06-01" };
        Assert.True(await sut.RestoreAsync(chapter, scene, "null-date"));
        Assert.Equal(string.Empty, scene.Date);
        Assert.Null(scene.DateRange);

        // Restoring a snapshot with a date clears any newer DateRange so the restored date takes effect.
        var datedPath = Path.Combine("/draft", "Snapshots", scene.Id, "dated.json");
        await files.WriteTextAsync(datedPath,
            """{"id":"dated","content":"<p>Dated</p>","meta":{"storyDate":"1893-04-02"}}""");
        scene.Date = "2026-07-01";
        scene.DateRange = new StoryDateRange { Start = "2026-07-01", End = "2026-07-04" };
        Assert.True(await sut.RestoreAsync(chapter, scene, "dated"));
        Assert.Equal("1893-04-02", scene.Date);
        Assert.Null(scene.DateRange);

        // Legacy snapshot that did not capture storyDate leaves existing dates intact.
        var noDateFieldPath = Path.Combine("/draft", "Snapshots", scene.Id, "legacy-no-date.json");
        await files.WriteTextAsync(noDateFieldPath,
            """{"id":"legacy-no-date","content":"<p>No date field</p>","meta":{"notes":"keep date"}}""");
        scene.Date = "2026-08-01";
        scene.DateRange = new StoryDateRange { Start = "2026-08-01" };
        Assert.True(await sut.RestoreAsync(chapter, scene, "legacy-no-date"));
        Assert.Equal("2026-08-01", scene.Date);
        Assert.NotNull(scene.DateRange);
    }
}
