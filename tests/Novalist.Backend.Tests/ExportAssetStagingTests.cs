using Novalist.Backend.Tests.TestHelpers;
using Novalist.Core.Services;
using NSubstitute;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed class ExportAssetStagingTests
{
    [Fact]
    public async Task StagedAssetsKeepDistinctNamesAndAreRemovedOnDisposal()
    {
        using var temp = new TempDir();
        var files = Substitute.For<IFileService>();
        var first = temp.Combine("first", "cover.png");
        var second = temp.Combine("second", "cover.png");
        files.ExistsAsync(Arg.Any<string>()).Returns(true);
        files.ReadBytesAsync(first).Returns([1, 2, 3]);
        files.ReadBytesAsync(second).Returns([4, 5, 6]);
        string stagedFirst, stagedSecond;

        using (var staging = new ExportAssetStaging(files))
        {
            stagedFirst = await staging.MaterializeAsync(first);
            stagedSecond = await staging.MaterializeAsync(second);
            Assert.Equal(stagedFirst, await staging.MaterializeAsync(first));
            Assert.Equal("cover.png", Path.GetFileName(stagedFirst));
            Assert.Equal("cover.png", Path.GetFileName(stagedSecond));
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(stagedFirst));
            Assert.Equal(new byte[] { 4, 5, 6 }, await File.ReadAllBytesAsync(stagedSecond));
        }

        Assert.False(File.Exists(stagedFirst));
        Assert.False(File.Exists(stagedSecond));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Path.GetDirectoryName(stagedFirst))));
    }

    [Fact]
    public async Task LocalMissingAndRemoteUrlsRetainTheirExistingMeaning()
    {
        using var temp = new TempDir();
        var local = temp.Combine("local.png");
        await File.WriteAllBytesAsync(local, [1]);
        var missing = temp.Combine("missing.png");
        using (var staging = new ExportAssetStaging(new FileService()))
        {
            Assert.Equal(local, await staging.MaterializeAsync(local));
            Assert.Equal(missing, await staging.MaterializeAsync(missing));
            Assert.Equal("https://example.test/image.png", await staging.MaterializeAsync("https://example.test/image.png"));
        }
        Assert.Equal(new byte[] { 1 }, await File.ReadAllBytesAsync(local));
    }

    [Fact]
    public async Task FailedReadDoesNotRetainEarlierStagedAssets()
    {
        using var temp = new TempDir();
        var files = Substitute.For<IFileService>();
        var first = temp.Combine("first.png");
        var second = temp.Combine("second.png");
        files.ExistsAsync(Arg.Any<string>()).Returns(true);
        files.ReadBytesAsync(first).Returns([1]);
        files.ReadBytesAsync(second).Returns(Task.FromException<byte[]>(new IOException("Offline")));
        string staged;
        using (var staging = new ExportAssetStaging(files))
        {
            staged = await staging.MaterializeAsync(first);
            await Assert.ThrowsAsync<IOException>(() => staging.MaterializeAsync(second));
        }
        Assert.False(File.Exists(staged));
    }

    [Fact]
    public async Task AStagedFileHeldOpenDuringDisposalDoesNotFailTheExport()
    {
        using var temp = new TempDir();
        var files = Substitute.For<IFileService>();
        var source = temp.Combine("held.png");
        files.ExistsAsync(Arg.Any<string>()).Returns(true);
        files.ReadBytesAsync(source).Returns([1]);
        var staging = new ExportAssetStaging(files, 3, 1);
        var staged = await staging.MaterializeAsync(source);

        using (var holder = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            staging.Dispose();
            Assert.Equal(1, holder.ReadByte());
        }

        // Unix permits unlinking a file while its open handle remains readable.
        if (OperatingSystem.IsWindows())
            Assert.True(File.Exists(staged));
        else
            Assert.False(File.Exists(staged));
    }

    [Fact]
    public async Task AReadOnlyStagingDirectoryDoesNotFailUnixExports()
    {
        // On Unix, holding a handle open does not prevent directory cleanup.
        // Exercise the retry and give-up path with a private read-only directory.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        using var temp = new TempDir();
        var files = Substitute.For<IFileService>();
        var source = temp.Combine("read-only.png");
        files.ExistsAsync(source).Returns(true);
        files.ReadBytesAsync(source).Returns([1]);
        using var staging = new ExportAssetStaging(files, 2, 1);
        var staged = await staging.MaterializeAsync(source);
        var directory = Path.GetDirectoryName(staged)!;
        var mode = File.GetUnixFileMode(directory);
        try
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            staging.Dispose();
            Assert.True(File.Exists(staged));
        }
        finally
        {
            if (Directory.Exists(directory)) File.SetUnixFileMode(directory, mode);
        }
        staging.Dispose();
        Assert.False(File.Exists(staged));
    }

    [Fact]
    public async Task AStagedFileReleasedWhileRetryingIsStillRemoved()
    {
        using var temp = new TempDir();
        var files = Substitute.For<IFileService>();
        var source = temp.Combine("late.png");
        files.ExistsAsync(Arg.Any<string>()).Returns(true);
        files.ReadBytesAsync(source).Returns([1]);
        var staging = new ExportAssetStaging(files, 50, 20);
        var staged = await staging.MaterializeAsync(source);
        var holder = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(100); holder.Dispose(); });

        staging.Dispose();
        await release;

        Assert.False(File.Exists(staged));
    }

    [Fact]
    public void DisposingWithNothingStagedIsANoOp()
    {
        var staging = new ExportAssetStaging(Substitute.For<IFileService>());
        staging.Dispose();
        staging.Dispose();
    }
}
