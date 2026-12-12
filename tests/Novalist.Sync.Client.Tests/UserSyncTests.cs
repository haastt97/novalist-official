using Novalist.Sync.Client.UserSync;
using Xunit;

namespace Novalist.Sync.Client.Tests;

public sealed class UserSyncTests : IDisposable
{
    private const string BaselineHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string RemoteHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string LocalHash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private readonly string root = Path.Combine(Path.GetTempPath(), "novalist-user-sync-tests", Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void HistoryPlansFromTheLastSharedRevision()
    {
        var baseline = Revision(null, BaselineHash);
        var remote = Revision(baseline.Id, RemoteHash);
        UserSyncRevision[] history = [remote, baseline];

        Assert.Equal(new(UserSyncAction.Upload), UserSyncHistory.Decide([], null, LocalHash));
        Assert.Equal(new(UserSyncAction.Unchanged), UserSyncHistory.Decide([], null, null));
        Assert.Equal(new(UserSyncAction.Pull, remote), UserSyncHistory.Decide(history, null, null));
        Assert.Equal(new(UserSyncAction.Unchanged, remote), UserSyncHistory.Decide(history, null, RemoteHash.ToUpperInvariant()));
        Assert.Equal(new(UserSyncAction.Pull, remote), UserSyncHistory.Decide(history, baseline.Id, BaselineHash));
        Assert.Equal(new(UserSyncAction.Upload, baseline), UserSyncHistory.Decide([baseline], baseline.Id, LocalHash));
        Assert.Equal(new(UserSyncAction.Conflict, remote), UserSyncHistory.Decide(history, baseline.Id, LocalHash));
        Assert.Equal(new(UserSyncAction.Conflict, remote), UserSyncHistory.Decide(history, null, LocalHash));
    }

    [Fact]
    public void HistoryPreservesSimultaneousEditsUntilResolutionReferencesBoth()
    {
        var baseline = Revision(null, BaselineHash);
        var remote = Revision(baseline.Id, RemoteHash);
        var local = Revision(baseline.Id, LocalHash);
        var resolved = Revision(remote.Id, RemoteHash) with { ResolvedParents = [local.Id] };

        Assert.Equal(new(UserSyncAction.Conflict), UserSyncHistory.Decide([local, baseline, remote], baseline.Id, LocalHash));
        Assert.Equal(new[] { local, remote }.OrderBy(item => item.Id), UserSyncHistory.Heads([local, baseline, remote]));
        Assert.Equal(resolved, Assert.Single(UserSyncHistory.Heads([resolved, local, baseline, remote])));
        Assert.Equal(new(UserSyncAction.Pull, resolved), UserSyncHistory.Decide([resolved, local, baseline, remote], local.Id, LocalHash));
    }

    [Fact]
    public void IncompleteOrInvalidHistoryCannotCauseAnUpload()
    {
        var baseline = Revision(null, BaselineHash);
        var remote = Revision(baseline.Id, RemoteHash);
        Assert.Throws<InvalidDataException>(() => UserSyncHistory.Decide([], baseline.Id, LocalHash));
        Assert.Throws<InvalidDataException>(() => UserSyncHistory.Heads([remote]));
        Assert.Throws<InvalidDataException>(() => UserSyncHistory.Heads([baseline, baseline]));
        Assert.Throws<InvalidDataException>(() => UserSyncHistory.Heads([remote, baseline with { ParentId = remote.Id }]));
        Assert.Throws<InvalidDataException>(() => UserSyncHistory.Heads([baseline, remote with { ResolvedParents = [baseline.Id] }]));
        Assert.Throws<InvalidDataException>(() => UserSyncHistory.Heads([baseline, remote with { ResolvedParents = [Guid.NewGuid()] }]));
    }

    [Fact]
    public async Task FolderStoresRecoverableCheckpointsAndPreservesBothBranches()
    {
        var folder = NewFolder("drive");
        var store = new FolderUserSyncStore(folder);
        var source = await NewProjectAsync("computer");
        using var original = await CaptureAsync(source);
        var baseline = await UserSyncCheckpoint.DescribeAsync(original, null, Ct);
        await store.PublishAsync(baseline, original, Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, ".sync-ignored.stage"), "interrupted transfer", Ct);
        Assert.Equal(baseline, Assert.Single(await store.ListAsync(Ct)));

        await using var checkpoint = await store.OpenAsync(baseline.Id, Ct);
        var otherDevice = Path.Combine(root, "phone");
        await ProjectCheckpoint.InstallAsync(checkpoint, otherDevice, UserSyncCheckpoint.MaxArchiveBytes, Ct);
        Assert.Equal("Opening", await ReadChapterAsync(otherDevice));

        await File.WriteAllTextAsync(ChapterPath(otherDevice), "Phone ending", Ct);
        await File.WriteAllTextAsync(ChapterPath(source), "Desktop ending", Ct);
        using var phone = await CaptureAsync(otherDevice);
        using var desktop = await CaptureAsync(source);
        var first = await UserSyncCheckpoint.DescribeAsync(phone, baseline.Id, Ct);
        var second = await UserSyncCheckpoint.DescribeAsync(desktop, baseline.Id, Ct);
        await Task.WhenAll(store.PublishAsync(first, phone, Ct), store.PublishAsync(second, desktop, Ct));
        Assert.Equal(new[] { first, second }.OrderBy(item => item.Id), UserSyncHistory.Heads(await store.ListAsync(Ct)));

        var resolved = await UserSyncCheckpoint.DescribeAsync(desktop, second.Id, Ct) with { ResolvedParents = [first.Id] };
        desktop.Position = 0;
        await store.PublishAsync(resolved, desktop, Ct);
        desktop.Position = 0;
        await store.PublishAsync(resolved, desktop, Ct);
        Assert.Equal(4, (await store.ListAsync(Ct)).Count);
        Assert.Equal(resolved.Id, Assert.Single(UserSyncHistory.Heads(await store.ListAsync(Ct))).Id);

        await using var replacement = await store.OpenAsync(resolved.Id, Ct);
        await UserSyncCheckpoint.VerifyAsync(resolved, replacement, Ct);
        await ProjectCheckpoint.InstallOrUpdateAsync(replacement, otherDevice, Ct);
        Assert.Equal("Desktop ending", await ReadChapterAsync(otherDevice));
        var recovery = Directory.GetFiles(Path.Combine(otherDevice, "Recovered edits"), "chapter.txt", SearchOption.AllDirectories);
        Assert.Equal("Phone ending", await File.ReadAllTextAsync(Assert.Single(recovery), Ct));
    }

    [Fact]
    public async Task FolderRejectsPartialAndCorruptArchivesWithoutPublishingThem()
    {
        var folder = NewFolder("cloud");
        var store = new FolderUserSyncStore(folder);
        using var archive = await CaptureAsync(await NewProjectAsync("project"));
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        using var truncated = new MemoryStream(archive.ToArray()[..^1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(revision, truncated, Ct));
        Assert.Empty(Directory.GetFiles(folder));

        await store.PublishAsync(revision, archive, Ct);
        var path = Assert.Single(Directory.GetFiles(folder));
        var data = await File.ReadAllBytesAsync(path, Ct);
        data[^1] ^= 1;
        await File.WriteAllBytesAsync(path, data, Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenAsync(revision.Id, Ct));
        await File.WriteAllBytesAsync(path, data[..^1], Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ListAsync(Ct));
    }

    [Fact]
    public async Task ConcurrentRetriesPublishOneImmutableRevision()
    {
        var folder = NewFolder("retry");
        var store = new FolderUserSyncStore(folder);
        using var archive = await CaptureAsync(await NewProjectAsync("project"));
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        using var retry = new MemoryStream(archive.ToArray());

        await Task.WhenAll(store.PublishAsync(revision, archive, Ct), store.PublishAsync(revision, retry, Ct));
        Assert.Equal(revision, Assert.Single(await store.ListAsync(Ct)));
        Assert.Single(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task LocalRevisionListingsDoNotSkipPayloadVerification()
    {
        var folder = NewFolder("local-revisions");
        var store = new FolderUserSyncStore(folder);
        using var archive = await CaptureAsync(await NewProjectAsync("project"));
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        await store.PublishAsync(revision, archive, Ct);
        var path = Assert.Single(Directory.GetFiles(folder));
        var stamp = File.GetLastWriteTimeUtc(path);
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(path, bytes, Ct);
        File.SetLastWriteTimeUtc(path, stamp);

        Assert.Equal(revision, Assert.Single(await store.ListAsync(Ct)));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenAsync(revision.Id, Ct));
    }

    [Fact]
    public async Task LocalRevisionListingsReflectDeletionAndRejectReplacementHeaders()
    {
        var folder = NewFolder("local-revisions");
        var store = new FolderUserSyncStore(folder);
        using var archive = await CaptureAsync(await NewProjectAsync("project"));
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        await store.PublishAsync(revision, archive, Ct);
        Assert.Equal(revision, Assert.Single(await store.ListAsync(Ct)));
        var path = Assert.Single(Directory.GetFiles(folder));
        var stamp = File.GetLastWriteTimeUtc(path);
        var length = checked((int)new FileInfo(path).Length);
        File.Delete(path);
        Assert.Empty(await store.ListAsync(Ct));
        await File.WriteAllBytesAsync(path, new byte[length], Ct);
        File.SetLastWriteTimeUtc(path, stamp);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ListAsync(Ct));
    }

    [Fact]
    public async Task ProviderHeaderCacheReusesOnlyMatchingStampsAndDoesNotSkipPayloadVerification()
    {
        var folder = NewFolder("known-stamps");
        var provider = new StampedFolder();
        var store = new FolderUserSyncStore(folder, provider);
        using var archive = await CaptureAsync(await NewProjectAsync("project"));
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        await store.PublishAsync(revision, archive, Ct);
        var path = Assert.Single(Directory.GetFiles(folder));
        var stamp = File.GetLastWriteTimeUtc(path);
        Assert.Equal(revision, Assert.Single(await store.ListAsync(Ct)));
        Assert.Equal(revision, Assert.Single(await store.ListAsync(Ct)));
        Assert.Equal(1, provider.Opens);

        var bytes = await File.ReadAllBytesAsync(path, Ct);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(path, bytes, Ct);
        File.SetLastWriteTimeUtc(path, stamp);
        Assert.Equal(revision, Assert.Single(await store.ListAsync(Ct)));
        Assert.Equal(1, provider.Opens);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenAsync(revision.Id, Ct));
        Assert.Equal(2, provider.Opens);

        File.SetLastWriteTimeUtc(path, stamp.AddSeconds(10));
        Assert.Equal(revision, Assert.Single(await store.ListAsync(Ct)));
        Assert.Equal(3, provider.Opens);
    }

    [Fact]
    public async Task HeaderCacheEvictsMissingRevisionsAndSkipsUnknownStamps()
    {
        var folder = NewFolder("changing-stamps");
        var provider = new StampedFolder { ReliableStamp = false };
        var store = new FolderUserSyncStore(folder, provider);
        using var archive = await CaptureAsync(await NewProjectAsync("project"));
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        await store.PublishAsync(revision, archive, Ct);
        Assert.Equal(revision, Assert.Single(await store.ListAsync(Ct)));
        Assert.Equal(revision, Assert.Single(await store.ListAsync(Ct)));
        Assert.Equal(2, provider.Opens);

        provider.ReliableStamp = true;
        Assert.Equal(revision, Assert.Single(await store.ListAsync(Ct)));
        var path = Assert.Single(Directory.GetFiles(folder));
        var stamp = File.GetLastWriteTimeUtc(path);
        var length = checked((int)new FileInfo(path).Length);
        File.Delete(path);
        Assert.Empty(await store.ListAsync(Ct));
        await File.WriteAllBytesAsync(path, new byte[length], Ct);
        File.SetLastWriteTimeUtc(path, stamp);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ListAsync(Ct));
        Assert.Equal(4, provider.Opens);
    }

    [Fact]
    public async Task LocalPreferencesDoNotChangeTheCheckpointFingerprintAfterInstallation()
    {
        var source = await NewProjectAsync("origin");
        var destination = await NewProjectAsync("destination");
        await File.WriteAllTextAsync(Path.Combine(source, ".novalist/settings.json"), """{"author":"Writer"}""", Ct);
        var localSettings = Path.Combine(destination, ".novalist/settings.json");
        await File.WriteAllTextAsync(localSettings, """{"author":"Local","overrides":{"theme":"local-theme"}}""", Ct);
        using var original = await CaptureAsync(source);
        var hash = await UserSyncCheckpoint.GetContentHashAsync(original, Ct);

        await ProjectCheckpoint.InstallOrUpdateAsync(original, destination, Ct);
        Assert.Contains("local-theme", await File.ReadAllTextAsync(localSettings, Ct));
        using var installed = await CaptureAsync(destination);
        Assert.Equal(hash, await UserSyncCheckpoint.GetContentHashAsync(installed, Ct));
        await File.WriteAllTextAsync(localSettings, """{"author":"Revised","overrides":{"theme":"local-theme"}}""", Ct);
        using var edited = await CaptureAsync(destination);
        Assert.NotEqual(hash, await UserSyncCheckpoint.GetContentHashAsync(edited, Ct));
    }

    private static UserSyncRevision Revision(Guid? parent, string hash) => new(Guid.NewGuid(), parent, hash, hash, 1);

    private string NewFolder(string name)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private async Task<string> NewProjectAsync(string name)
    {
        var project = NewFolder(name);
        Directory.CreateDirectory(Path.Combine(project, ".novalist"));
        Directory.CreateDirectory(Path.Combine(project, "Research"));
        await File.WriteAllTextAsync(Path.Combine(project, ".novalist/project.json"),
            """{"id":"same-project","books":[],"worldBibleFolder":"World Bible"}""", Ct);
        await File.WriteAllTextAsync(ChapterPath(project), "Opening", Ct);
        return project;
    }

    private static string ChapterPath(string project) => Path.Combine(project, "Research/chapter.txt");

    private static Task<string> ReadChapterAsync(string project) => File.ReadAllTextAsync(ChapterPath(project), Ct);

    private static async Task<MemoryStream> CaptureAsync(string project)
    {
        var stream = new MemoryStream();
        await ProjectCheckpoint.CreateAsync(project, stream, () => ProjectContentSelection.Read(project), Ct);
        stream.Position = 0;
        return stream;
    }

    private sealed class StampedFolder : IUserSyncFolder
    {
        public bool ReliableStamp { get; set; } = true;
        public int Opens { get; private set; }
        public Task<IReadOnlyList<string>> GetFilesAsync(string directory, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Directory.GetFiles(directory));

        public Task<UserSyncFileStamp?> GetFileStampAsync(string path, CancellationToken ct)
        {
            var file = new FileInfo(path);
            return Task.FromResult<UserSyncFileStamp?>(new(file.Length, ReliableStamp ? file.LastWriteTimeUtc : DateTime.UnixEpoch));
        }

        public Task<Stream> OpenReadAsync(string path, CancellationToken ct)
        {
            Opens++;
            return Task.FromResult<Stream>(File.OpenRead(path));
        }

        public async Task StageAsync(string path, Func<Stream, CancellationToken, Task> write, CancellationToken ct)
        {
            await using var file = File.Create(path);
            await write(file, ct);
        }

        public Task MoveAsync(string source, string destination, CancellationToken ct)
        {
            File.Move(source, destination);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string path, CancellationToken ct)
        {
            File.Delete(path);
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
