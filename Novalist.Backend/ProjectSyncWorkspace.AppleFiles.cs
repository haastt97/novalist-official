#if NOVALIST_COLLABORATION
using System.Collections.Concurrent;
using System.Text.Json;
using Novalist.Sync.Client;
using Novalist.Sync.Client.UserSync;

namespace Novalist.Backend;

internal sealed partial class ProjectSyncWorkspace
{
    internal sealed record AppleFileOperations(
        Func<string, string?, CancellationToken, Task<string[]>> List,
        Func<string, string, string, CancellationToken, Task<bool>> PrepareRead,
        Func<string, string, string, string, CancellationToken, Task> Commit);

    internal static AppleFileOperations? AppleFiles(bool supported,
        Func<string, object, CancellationToken, Task<JsonElement>> request)
    {
        if (!supported) return null;
        return new(
            async (accountId, projectFolder, ct) => (await request("collaboration/icloudList", new { accountId, projectFolder }, ct))
                .Deserialize<string[]>() ?? throw new IOException("iCloud Drive returned no file listing."),
            async (accountId, projectFolder, revisionName, ct) =>
                (await request("collaboration/icloudPrepareRead", new { accountId, projectFolder, revisionName }, ct)).GetBoolean(),
            (accountId, projectFolder, revisionName, stagedPath, ct) =>
                request("collaboration/icloudCommit", new { accountId, projectFolder, revisionName, stagedPath }, ct));
    }

    internal sealed class AppleAccountSyncFolder(string directory, string project, string account, AppleFileOperations files) : IUserSyncFolder
    {
        private readonly ConcurrentDictionary<string, string> staging = new(StringComparer.Ordinal);

        public async Task<IReadOnlyList<string>> GetFilesAsync(string path, CancellationToken ct)
        {
            if (path != directory) throw new InvalidDataException("The selected iCloud folder is invalid.");
            var names = await files.List(account, project, ct);
            var local = Directory.Exists(path) ? Directory.EnumerateFiles(path).Select(Path.GetFileName).OfType<string>() : [];
            var paths = names.Concat(local).Distinct(StringComparer.Ordinal)
                .Where(IsRevisionName)
                .Select(name => SharedProjectPath.Resolve(directory, name)).ToArray();
            var downloading = false;
            foreach (var revision in paths.Where(candidate => !File.Exists(candidate)))
                if (!await files.PrepareRead(account, project, RevisionName(revision), ct)) downloading = true;
            if (downloading) throw DownloadPending();
            return paths;
        }

        public async Task<UserSyncFileStamp?> GetFileStampAsync(string path, CancellationToken ct)
        {
            await PrepareReadAsync(path, ct);
            var file = new FileInfo(path);
            return file.Exists ? new UserSyncFileStamp(file.Length, file.LastWriteTimeUtc) : null;
        }

        public async Task<Stream> OpenReadAsync(string path, CancellationToken ct)
        {
            await PrepareReadAsync(path, ct);
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 65536, FileOptions.Asynchronous);
        }

        private async Task PrepareReadAsync(string path, CancellationToken ct)
        {
            if (!await files.PrepareRead(account, project, RevisionName(path), ct))
                throw DownloadPending();
        }

        private static IOException DownloadPending() =>
            new("iCloud Drive is downloading project revisions. Try syncing again once it finishes.");

        public async Task StageAsync(string path, Func<Stream, CancellationToken, Task> write, CancellationToken ct)
        {
            var file = Path.Combine(Path.GetTempPath(), $".novalist-icloud-{Guid.NewGuid():N}.stage");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var output = new FileStream(file, options);
            try
            {
                await using (output)
                {
                    await write(output, ct);
                    output.Flush(flushToDisk: true);
                }
                if (!staging.TryAdd(path, file)) throw new IOException("The iCloud revision is already being staged.");
            }
            catch
            {
                File.Delete(file);
                throw;
            }
        }

        public Task MoveAsync(string source, string destination, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!staging.TryGetValue(source, out var file)) throw new IOException("The staged iCloud revision is missing.");
            // Once handed off, keep the private spool until the native file coordinator finishes.
            return files.Commit(account, project, RevisionName(destination), file, CancellationToken.None);
        }

        public Task DeleteAsync(string path, CancellationToken ct)
        {
            if (staging.TryRemove(path, out var file)) File.Delete(file);
            return Task.CompletedTask;
        }

        private string RevisionName(string path)
        {
            var name = Path.GetFileName(path);
            return IsRevisionName(name) && path == SharedProjectPath.Resolve(directory, name) ? name :
                throw new InvalidDataException("The iCloud revision path is invalid.");
        }

        private static bool IsRevisionName(string name) => name.EndsWith(".nvsync", StringComparison.Ordinal) &&
            Guid.TryParseExact(name[..^7], "N", out _);
    }
}
#endif
