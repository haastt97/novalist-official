using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Novalist.Sync.Client.UserSync;

/// <summary>
/// Stores a revision's metadata and checkpoint as one immutable file. A provider
/// can still deliver child files first, so ancestry is validated before choosing an update.
/// </summary>
public sealed class FolderUserSyncStore(string root, IUserSyncFolder? folder = null) : IUserSyncStore
{
    private const string RevisionExtension = ".nvsync";
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxCachedHeaders = 4096;
    private readonly string root = Path.GetFullPath(root);
    private readonly IUserSyncFolder folder = folder ?? new PhysicalUserSyncFolder();
    private readonly Dictionary<Guid, CachedHeader> cachedHeaders = [];

    public async Task<IReadOnlyList<UserSyncRevision>> ListAsync(CancellationToken ct)
    {
        var revisions = new List<UserSyncRevision>();
        foreach (var file in await folder.GetFilesAsync(root, ct))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            if (!name.EndsWith(RevisionExtension, StringComparison.Ordinal) ||
                !Guid.TryParseExact(name[..^RevisionExtension.Length], "N", out var id))
                continue;
            revisions.Add(await ListHeaderAsync(id, ct));
        }
        lock (cachedHeaders)
        {
            if (cachedHeaders.Count != 0)
            {
                var ids = revisions.Select(revision => revision.Id).ToHashSet();
                foreach (var id in cachedHeaders.Keys.Where(id => !ids.Contains(id)).ToArray()) cachedHeaders.Remove(id);
            }
        }
        return revisions;
    }

    private async Task<UserSyncRevision> ListHeaderAsync(Guid id, CancellationToken ct)
    {
        var path = RevisionPath(id);
        var stamp = await folder.GetFileStampAsync(path, ct);
        if (stamp is not { Length: > 0 } || stamp.Value.LastWriteTimeUtc <= DateTime.UnixEpoch)
            stamp = null;
        lock (cachedHeaders)
        {
            if (stamp is UserSyncFileStamp current &&
                cachedHeaders.TryGetValue(id, out var cached) && cached.Stamp == current)
                return cached.Revision;
            cachedHeaders.Remove(id);
        }
        await using var input = await folder.OpenReadAsync(path, ct);
        var revision = await ReadHeaderAsync(input, id, ct, stamp?.Length);
        if (stamp is UserSyncFileStamp before && await folder.GetFileStampAsync(path, ct) == before)
        {
            lock (cachedHeaders)
            {
                if (cachedHeaders.Count < MaxCachedHeaders) cachedHeaders[id] = new(before, revision);
            }
        }
        return revision;
    }

    public async Task<Stream> OpenAsync(Guid id, CancellationToken ct)
    {
        await using var input = await folder.OpenReadAsync(RevisionPath(id), ct);
        var revision = await ReadHeaderAsync(input, id, ct);
        return await StageVerifiedAsync(input, revision, ct);
    }

    public async Task PublishAsync(UserSyncRevision revision, Stream checkpoint, CancellationToken ct)
    {
        UserSyncCheckpoint.ValidateRevision(revision);
        await using var staged = await StageVerifiedAsync(checkpoint, revision, ct);
        var existing = await ListAsync(ct);
        if (existing.FirstOrDefault(item => item.Id == revision.Id) is { } duplicate)
        {
            if (!Equivalent(duplicate, revision)) throw new IOException("A different sync revision already uses this ID.");
            await using var verified = await OpenAsync(revision.Id, ct);
            return;
        }
        var existingIds = existing.Select(item => item.Id).ToHashSet();
        if (revision.Parents().Any(parent => !existingIds.Contains(parent)))
            throw new IOException("A revision cannot be published before its parent arrives.");
        UserSyncHistory.Heads([..existing, revision]);

        var temporary = Path.Combine(root, $".sync-{Guid.NewGuid():N}.stage");
        try
        {
            await folder.StageAsync(temporary, async (output, token) =>
            {
                var header = JsonSerializer.SerializeToUtf8Bytes(revision);
                var size = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(size, header.Length);
                await output.WriteAsync(size, token);
                await output.WriteAsync(header, token);
                await staged.CopyToAsync(output, token);
            }, ct);
            try { await folder.MoveAsync(temporary, RevisionPath(revision.Id), ct); }
            catch (IOException)
            {
                var published = (await ListAsync(ct)).FirstOrDefault(item => item.Id == revision.Id);
                if (published is null || !Equivalent(published, revision)) throw;
                await using var verified = await OpenAsync(revision.Id, ct);
            }
        }
        finally
        {
            try { await folder.DeleteAsync(temporary, CancellationToken.None); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Interrupted staging is invisible to readers and must not mask a publication result.
            }
        }
    }

    private string RevisionPath(Guid id) => Path.Combine(root, $"{id:N}{RevisionExtension}");

    private static bool Equivalent(UserSyncRevision left, UserSyncRevision right) =>
        left.Id == right.Id && left.ParentId == right.ParentId && left.Length == right.Length &&
        UserSyncCheckpoint.SameHash(left.ContentHash, right.ContentHash) &&
        UserSyncCheckpoint.SameHash(left.ArchiveHash, right.ArchiveHash) &&
        (left.ResolvedParents ?? []).Order().SequenceEqual((right.ResolvedParents ?? []).Order());

    private static async Task<UserSyncRevision> ReadHeaderAsync(Stream input, Guid expectedId, CancellationToken ct,
        long? stampedLength = null)
    {
        try
        {
            var lengthBytes = new byte[sizeof(int)];
            await input.ReadExactlyAsync(lengthBytes, ct);
            var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
            if (length is <= 0 or > MaxHeaderBytes) throw new InvalidDataException("Invalid sync revision header size.");
            var json = new byte[length];
            await input.ReadExactlyAsync(json, ct);
            var revision = JsonSerializer.Deserialize<UserSyncRevision>(json);
            if (revision is null || revision.Id != expectedId)
                throw new InvalidDataException("The sync revision metadata does not match the file name.");
            UserSyncCheckpoint.ValidateRevision(revision);
            if ((input.CanSeek && input.Length - input.Position != revision.Length) ||
                (stampedLength.HasValue && stampedLength != sizeof(int) + length + revision.Length))
                throw IncompleteRevision();
            return revision;
        }
        catch (Exception ex) when (ex is EndOfStreamException or JsonException)
        {
            throw new InvalidDataException("A sync revision has incomplete metadata. Let the storage provider finish syncing and retry.", ex);
        }
    }

    private static async Task<FileStream> StageVerifiedAsync(Stream input, UserSyncRevision revision, CancellationToken ct)
    {
        var stagingPath = Path.Combine(Path.GetTempPath(), $".novalist-sync-{Guid.NewGuid():N}");
        var staged = CreatePrivateFile(stagingPath, FileAccess.ReadWrite, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            await CopyVerifiedAsync(input, staged, revision, ct);
            staged.Position = 0;
            await UserSyncCheckpoint.VerifyContentAsync(revision, staged, ct);
            return staged;
        }
        catch
        {
            await staged.DisposeAsync();
            throw;
        }
    }

    private static async Task CopyVerifiedAsync(Stream input, Stream output, UserSyncRevision revision, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var remaining = revision.Length;
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                remaining -= read;
                if (remaining < 0) throw IncompleteRevision();
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            if (remaining != 0 || !UserSyncCheckpoint.SameHash(Convert.ToHexString(hash.GetHashAndReset()), revision.ArchiveHash))
                throw IncompleteRevision();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static InvalidDataException IncompleteRevision() =>
        new("The revision's project data is incomplete or changed. Let the storage provider finish syncing and retry.");

    private sealed record CachedHeader(UserSyncFileStamp Stamp, UserSyncRevision Revision);

    private static FileStream CreatePrivateFile(string path, FileAccess access, FileOptions options)
    {
        var settings = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = access,
            Share = FileShare.None,
            BufferSize = 64 * 1024,
            Options = options
        };
        if (!OperatingSystem.IsWindows()) settings.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, settings);
    }

    private sealed class PhysicalUserSyncFolder : IUserSyncFolder
    {
        public Task<IReadOnlyList<string>> GetFilesAsync(string directory, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<string>>(Directory.GetFiles(directory));
        }

        public Task<Stream> OpenReadAsync(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (new FileInfo(path).LinkTarget is not null) throw new IOException("A sync revision must be stored as a regular file.");
            return Task.FromResult<Stream>(new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, bufferSize: 64 * 1024, FileOptions.Asynchronous));
        }

        public async Task StageAsync(string path, Func<Stream, CancellationToken, Task> write, CancellationToken ct)
        {
            await using var file = CreatePrivateFile(path, FileAccess.Write, FileOptions.Asynchronous);
            await write(file, ct);
            await file.FlushAsync(ct);
            file.Flush(flushToDisk: true);
        }

        public Task MoveAsync(string source, string destination, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            File.Move(source, destination, overwrite: false);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            File.Delete(path);
            return Task.CompletedTask;
        }
    }
}
