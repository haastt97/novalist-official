using System.IO.Compression;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class SecurityHardeningTests : IDisposable
{
    private readonly string _root;

    public SecurityHardeningTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nl-sec-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(".git./config")]
    [InlineData(".git /hooks/post-checkout")]
    [InlineData("sub/.git./config")]
    public async Task ArchiveService_RejectsTrailingDotOrSpaceGitSegments(string entryName)
    {
        var zipPath = Path.Combine(_root, "bad.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var meta = zip.CreateEntry(".novalist/project.json");
            using (var w = new StreamWriter(meta.Open()))
                w.Write("""{"name":"Book","books":[{"id":"b1","name":"Book","folderName":"Book"}]}""");

            var bad = zip.CreateEntry(entryName);
            using (var w = new StreamWriter(bad.Open()))
                w.Write("[core]\n\tfsmonitor = evil");
        }

        var svc = new ArchiveService();
        var extractDir = Path.Combine(_root, "extract");
        var count = await svc.ExtractToDirectoryAsync(zipPath, extractDir);
        Assert.Equal(1, count);
        Assert.False(Directory.Exists(Path.Combine(extractDir, ".git")));

        var restoreDir = Path.Combine(_root, "restore");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            svc.RestoreProjectAsync(zipPath, restoreDir, replaceExisting: true));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a:b")]
    [InlineData("...")]
    [InlineData("")]
    public async Task ExtensionGalleryService_RejectsUnsafeExtensionIds(string badId)
    {
        var extDir = Path.Combine(_root, "ext");
        var dlDir = Path.Combine(_root, "dl");
        Directory.CreateDirectory(extDir);
        Directory.CreateDirectory(dlDir);
        var svc = new ExtensionGalleryService(new HttpClient(), extDir, dlDir);

        var zipPath = Path.Combine(_root, "dummy.zip");
        using (ZipFile.Open(zipPath, ZipArchiveMode.Create)) { }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.InstallExtensionAsync(zipPath, new GalleryEntry { Id = badId, Repo = "o/r" }, new GalleryRelease { Version = "1.0.0" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.UninstallExtensionAsync(badId));
    }

    [Fact]
    public async Task ExtensionGalleryService_RejectsInvalidDownloadFilenameAndUnsafeZipEntries()
    {
        var extDir = Path.Combine(_root, "ext");
        var dlDir = Path.Combine(_root, "dl");
        Directory.CreateDirectory(extDir);
        Directory.CreateDirectory(dlDir);
        var svc = new ExtensionGalleryService(new HttpClient(), extDir, dlDir);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.DownloadExtensionZipAsync(new GalleryRelease { ZipDownloadUrl = "https://example.com/releases/" }));

        var symlinkZip = Path.Combine(_root, "symlink.zip");
        using (var zip = ZipFile.Open(symlinkZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("link.txt");
            e.ExternalAttributes = (0xa000 | 0x1ff) << 16;
            using var w = new StreamWriter(e.Open());
            w.Write("/etc/passwd");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.InstallExtensionAsync(symlinkZip, new GalleryEntry { Id = "good-ext", Repo = "o/r" }, new GalleryRelease { Version = "1.0.0" }));

        var colonZip = Path.Combine(_root, "colon.zip");
        using (var zip = ZipFile.Open(colonZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("a:b.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("x");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.InstallExtensionAsync(colonZip, new GalleryEntry { Id = "good-ext", Repo = "o/r" }, new GalleryRelease { Version = "1.0.0" }));
    }
}
