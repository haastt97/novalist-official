#if NOVALIST_COLLABORATION
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using Novalist.Sync.Client;
using Novalist.Sync.Client.UserSync;

namespace Novalist.Backend;

internal sealed partial class ProjectSyncWorkspace
{
    private readonly ConcurrentDictionary<Guid, byte> activeDriveSyncs = new();

    private static async Task<T> RunSyncStorageAsync<T>(Link link, Func<Task<T>> operation)
    {
        if (link.Mode != GoogleMode || WorkspaceRequestContext.Lease is not { Held: true } lease)
            return await operation();

        // The store and archive are already fixed to this link. Keep the lease while
        // touching the workspace, and let unrelated saves run during Drive requests.
        lease.Yield();
        try { return await operation(); }
        finally { await lease.ReacquireAsync(); }
    }

    private async Task EnsureDriveSyncCurrentAsync(string root, Link link, long? epoch, CancellationToken ct)
    {
        if (link.Mode != GoogleMode) return;
        if (workspace.Coordinator?.Epoch != epoch || workspace.Projects.ProjectRoot is null ||
            CurrentRoot() != root || await ReadLinkAsync(root, ct) != link)
            throw new InvalidOperationException("The project or sync setup changed while waiting for Google Drive. Open the current project and retry.");
        workspace.RequireNoSharedSession();
        // A different window can disconnect or change accounts while Drive is
        // responding without changing the project's saved sync link.
        _ = await ConfirmGoogleAccountAsync(link.AccountId, ct);
    }

    private static string WorkingCopyPath(string folder, bool? mustBeEmpty)
    {
        if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("Choose a local working copy folder.");
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var parent = Path.GetDirectoryName(path);
        if (parent is null || !Directory.Exists(parent))
            throw new IOException("Choose a working copy on this device. Cloud folders are selected separately.");
        _ = SharedProjectPath.Resolve(path, ".novalist/project.json");
        if (mustBeEmpty == true && (File.Exists(path) || Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any()))
            throw new IOException("Choose a new or empty folder for the local copy.");
        if (mustBeEmpty == false && !File.Exists(Path.Combine(path, ".novalist", "project.json")))
            throw new IOException("Use a local working copy to sync this project.");
        return path;
    }

    private static bool IsWithin(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string SafeFolderName(string name)
    {
        var characters = name.Where(c => !char.IsControl(c) && !"/\\:*?\"<>|".Contains(c)).Take(64).ToArray();
        var result = new string(characters).Trim().Trim('.');
        return result.Length == 0 ? "Project" : result;
    }

    // Build a portable sync checkpoint, using the same project boundary as collaboration.
    // Physical working copies are intentionally separate from the cloud provider.
    private async Task<FileStream> CaptureAsync(string root, CancellationToken ct)
    {
        var capture = TemporaryArchive();
        try
        {
            await ProjectCheckpoint.CreateAsync(root, capture, () => ProjectContentSelection.Read(root), ct);
            capture.Position = 0;
            return capture;
        }
        catch
        {
            await capture.DisposeAsync();
            throw;
        }
    }

    private FileStream TemporaryArchive()
    {
        Directory.CreateDirectory(settings);
        var path = Path.Combine(settings, Guid.NewGuid().ToString("N") + ".checkpoint");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose,
            BufferSize = 65536
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private async Task<Stream> OpenArchiveAsync(IUserSyncStore store, Guid version, CancellationToken ct)
    {
        var input = await store.OpenAsync(version, ct);
        if (input.CanSeek) return input;
        await using var source = input;
        var local = TemporaryArchive();
        try
        {
            await source.CopyToAsync(local, ct);
            local.Position = 0;
            return local;
        }
        catch
        {
            await local.DisposeAsync();
            throw;
        }
    }

    private static UserSyncRevision AttributeRevision(UserSyncRevision revision, Link link) =>
        revision with { SourceDevice = link.Id, PublishedAt = DateTimeOffset.UtcNow };

    private static async Task<UserSyncRevision> PublishAsync(
        IUserSyncStore store, Stream capture, Link link, CancellationToken ct)
    {
        var revision = AttributeRevision(await UserSyncCheckpoint.DescribeAsync(capture, link.Baseline, ct), link);
        capture.Position = 0;
        await store.PublishAsync(revision, capture, ct);
        return revision;
    }

    // Authorization at the start of a transfer can outlive the connected
    // account. Check again before installing or reopening the working copy.
    private async Task ConfirmDownloadAccountAsync(Link link, CancellationToken ct)
    {
        if (link.Mode == GoogleMode) await ConfirmGoogleAccountAsync(link.AccountId, ct);
        if (link.Mode == AppleMode) await ResolveAppleAsync(ct, link.AccountId);
    }

    private async Task InstallAsync(
        IUserSyncStore store, UserSyncRevision incoming, string root, Link link, CancellationToken ct, string? expectedLocal = null)
    {
        await using var archive = await OpenArchiveAsync(store, incoming.Id, ct);
        await InstallAsync(archive, incoming, root, link, ct, expectedLocal);
    }

    private async Task InstallAsync(
        Stream archive, UserSyncRevision incoming, string root, Link link, CancellationToken ct, string? expectedLocal)
    {
        await UserSyncCheckpoint.VerifyAsync(incoming, archive, ct);
        if (expectedLocal is not null)
        {
            await using var check = await CaptureAsync(root, ct);
            if (await UserSyncCheckpoint.GetContentHashAsync(check, ct) != expectedLocal)
                throw new IOException("The project changed during sync. Both versions were kept. Try again.");
        }
        await ConfirmDownloadAccountAsync(link, ct);
        archive.Position = 0;
        await ProjectCheckpoint.InstallOrUpdateAsync(archive, root, ct);
    }

    private async Task VerifyInstalledIdentityAsync(IUserSyncStore store, UserSyncRevision incoming,
        string root, Link link, CancellationToken ct)
    {
        await using var archive = await OpenArchiveAsync(store, incoming.Id, ct);
        await UserSyncCheckpoint.VerifyAsync(incoming, archive, ct);
        await VerifyProjectIdentityAsync(archive, root, ct);
        await ConfirmDownloadAccountAsync(link, ct);
    }

    private static async Task VerifyProjectIdentityAsync(Stream archive, string root, CancellationToken ct)
    {
        const string manifest = ".novalist/project.json";
        archive.Position = 0;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        var entry = zip.GetEntry("files/" + manifest);
        if (entry is null || entry.Length > 64 * 1024 * 1024)
            throw new InvalidDataException("The sync revision has no valid project identity.");
        await using var source = entry.Open();
        await using var local = File.OpenRead(SharedProjectPath.Resolve(root, manifest));
        using var published = await JsonDocument.ParseAsync(source, cancellationToken: ct);
        using var existing = await JsonDocument.ParseAsync(local, cancellationToken: ct);
        if (published.RootElement.GetProperty("id").GetString() != existing.RootElement.GetProperty("id").GetString())
            throw new IOException("The local folder belongs to another project. Choose a new local folder.");
    }
}
#endif
