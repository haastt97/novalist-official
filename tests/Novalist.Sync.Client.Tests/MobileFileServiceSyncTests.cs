using Novalist.Core.Services;
using Xunit;

namespace Novalist.Sync.Client.Tests;

public sealed class MobileFileServiceSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novalist-mobile-sync-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ContentSelectionAndCheckpointCreateAndInstallRouteThroughSyncFileSystem()
    {
        var ct = TestContext.Current.CancellationToken;
        var backingSource = Path.Combine(_root, "backing-source");
        var backingDest = Path.Combine(_root, "backing-dest");
        var virtualSource = Path.Combine(_root, "virtual-saf-source");
        var virtualDest = Path.Combine(_root, "virtual-saf-dest");

        var project = new ProjectService(new FileService());
        await project.CreateProjectAsync(backingSource, "MobileNovel", "Book 1");
        var realSourceRoot = project.ProjectRoot!;
        var chapter = await project.CreateChapterAsync("Chapter 1");
        var scene = await project.CreateSceneAsync(chapter.Guid, "Scene 1");
        await project.WriteSceneContentAsync(chapter, scene, "<p>Synced through virtual provider.</p>");

        // Add private/excluded items that must be skipped through ISyncFileSystem too.
        var snapshotsDir = Path.Combine(realSourceRoot, "World Bible", "Snapshots");
        Directory.CreateDirectory(snapshotsDir);
        await File.WriteAllTextAsync(Path.Combine(snapshotsDir, "snap.txt"), "skip", ct);
        Directory.CreateDirectory(Path.Combine(realSourceRoot, "Research", ".hidden-dir"));
        await File.WriteAllTextAsync(Path.Combine(realSourceRoot, "Research", ".hidden-dir", "a.txt"), "skip", ct);
        await File.WriteAllTextAsync(Path.Combine(realSourceRoot, "Research", ".secret"), "skip", ct);
        await File.WriteAllTextAsync(Path.Combine(realSourceRoot, "Research", "note.txt"), "keep", ct);
        Directory.CreateDirectory(Path.Combine(realSourceRoot, "Research", "extensions"));
        await File.WriteAllTextAsync(Path.Combine(realSourceRoot, "Research", "extensions", "ext.js"), "skip", ct);

        // Backing virtual filesystem: virtualSource & virtualDest do NOT exist on real disk!
        var fs = new VirtualSyncFileSystem((virtualSource, realSourceRoot), (virtualDest, backingDest));
        Assert.False(Directory.Exists(virtualSource));
        Assert.False(Directory.Exists(virtualDest));

        var selected = ProjectContentSelection.Read(virtualSource, fs);
        Assert.Contains(".novalist/project.json", selected);
        Assert.Contains("Research/note.txt", selected);
        Assert.DoesNotContain(selected, path => path.Contains("Snapshots", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(selected, path => path.Contains(".secret", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(selected, path => path.Contains(".hidden-dir", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(selected, path => path.Contains("extensions", StringComparison.OrdinalIgnoreCase));

        // Exercise all three CreateAsync overloads with ISyncFileSystem.
        using (var archive1 = new MemoryStream())
        {
            await ProjectCheckpoint.CreateAsync(virtualSource, archive1, () => ProjectContentSelection.Read(virtualSource, fs), ct, fs);
            Assert.True(archive1.Length > 0);
        }
        using (var archive2 = new MemoryStream())
        {
            await ProjectCheckpoint.CreateAsync(virtualSource, archive2, () => ProjectContentSelection.Read(virtualSource, fs), [], ct, fs);
            Assert.True(archive2.Length > 0);
        }
        using var archive = new MemoryStream();
        await ProjectCheckpoint.CreateAsync(virtualSource, archive, () => ProjectContentSelection.Read(virtualSource, fs),
            new SharedProjectState([], []), ct, progress: null, fileSystem: fs);
        archive.Position = 0;

        await ProjectCheckpoint.InstallAsync(archive, virtualDest, 10 * 1024 * 1024, ct, fs);
        Assert.False(Directory.Exists(virtualDest));
        Assert.True(File.Exists(Path.Combine(backingDest, ".novalist", "project.json")));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(backingDest, "Research", "note.txt"), ct));

        // Installing into an existing virtual destination throws IOException.
        archive.Position = 0;
        await Assert.ThrowsAsync<IOException>(() =>
            ProjectCheckpoint.InstallAsync(archive, virtualDest, 10 * 1024 * 1024, ct, fs));

        // Installing when a file already exists at virtual destination also throws IOException.
        var existingFileVirtual = Path.Combine(_root, "virtual-file-collision");
        var existingFileReal = Path.Combine(_root, "real-file-collision");
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(existingFileReal, "occupied", ct);
        var collisionFs = new VirtualSyncFileSystem((existingFileVirtual, existingFileReal));
        archive.Position = 0;
        await Assert.ThrowsAsync<IOException>(() =>
            ProjectCheckpoint.InstallAsync(archive, existingFileVirtual, 10 * 1024 * 1024, ct, collisionFs));

        // A write failure mid-publish cleans up the partial virtual destination.
        var failingDest = Path.Combine(_root, "virtual-fail-dest");
        var failingBacking = Path.Combine(_root, "backing-fail-dest");
        var failingFs = new VirtualSyncFileSystem((failingDest, failingBacking)) { FailOnWrite = true };
        archive.Position = 0;
        await Assert.ThrowsAsync<IOException>(() =>
            ProjectCheckpoint.InstallAsync(archive, failingDest, 10 * 1024 * 1024, ct, failingFs));
        Assert.False(Directory.Exists(failingBacking));
    }

    private sealed class VirtualSyncFileSystem(params (string VirtualRoot, string RealRoot)[] mounts) : ISyncFileSystem
    {
        public bool FailOnWrite { get; set; }

        private string Map(string path)
        {
            var full = Path.GetFullPath(path);
            foreach (var (virtualRoot, realRoot) in mounts)
            {
                var v = Path.TrimEndingDirectorySeparator(Path.GetFullPath(virtualRoot));
                if (full.Equals(v, StringComparison.OrdinalIgnoreCase)) return realRoot;
                if (full.StartsWith(v + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return Path.Combine(realRoot, full[(v.Length + 1)..]);
            }
            return full;
        }

        private string Unmap(string virtualDirectory, string realChild) =>
            Path.Combine(virtualDirectory, Path.GetFileName(realChild));

        public bool Exists(string path) => File.Exists(Map(path));
        public bool DirectoryExists(string path) => Directory.Exists(Map(path));
        public byte[] ReadAllBytes(string path) => File.ReadAllBytes(Map(path));
        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(File.ReadAllBytes(Map(path)), writable: false));

        public Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default)
        {
            if (FailOnWrite) throw new IOException("Simulated SAF write failure.");
            var mapped = Map(path);
            Directory.CreateDirectory(Path.GetDirectoryName(mapped)!);
            return File.WriteAllBytesAsync(mapped, bytes, cancellationToken);
        }

        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(Map(path));
            return Task.CompletedTask;
        }

        public Task DeleteDirectoryAsync(string path, bool recursive = true, CancellationToken cancellationToken = default)
        {
            var mapped = Map(path);
            if (Directory.Exists(mapped)) Directory.Delete(mapped, recursive);
            return Task.CompletedTask;
        }

        public IReadOnlyList<string> EnumerateFiles(string directory) =>
            Directory.GetFiles(Map(directory)).Select(child => Unmap(directory, child)).ToArray();

        public IReadOnlyList<string> EnumerateDirectories(string directory) =>
            Directory.GetDirectories(Map(directory)).Select(child => Unmap(directory, child)).ToArray();
    }
}
