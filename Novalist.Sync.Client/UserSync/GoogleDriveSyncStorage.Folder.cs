using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Novalist.Sync.Client.UserSync;

public sealed partial class GoogleDriveSyncStorage
{
    private async Task<DriveFile> UploadRevisionAsync(string folder, string name, string staged, CancellationToken ct)
    {
        var length = new FileInfo(staged).Length;
        var id = await GenerateIdAsync(ct);
        return await CompleteCreateAsync(id, async () =>
        {
            using var begin = new HttpRequestMessage(HttpMethod.Post, UploadEndpoint +
                $"?uploadType=resumable&fields={Uri.EscapeDataString(RevisionFields)}")
            {
                Content = JsonContent.Create(new DriveWrite(id, name, RevisionMime, [folder]), GoogleDriveJson.Default.DriveWrite)
            };
            begin.Headers.Add("X-Upload-Content-Type", RevisionMime);
            begin.Headers.Add("X-Upload-Content-Length", length.ToString(CultureInfo.InvariantCulture));
            using var session = await SendAsync(begin, ct);
            RequireSuccess(session);
            var target = UploadLocation(session.Headers.Location);
            long received = 0;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                using var status = await SendUploadAsync(target, staged, received, length, ct);
                if ((int)status.StatusCode != 308)
                    return await ReadJsonAsync(status, GoogleDriveJson.Default.DriveFile, ct);
                received = BytesReceived(status, length);
            }
            throw new IOException("Google Drive could not complete this upload. Retry to continue syncing.");
        }, RevisionFields, ct);
    }

    private async Task<HttpResponseMessage> SendUploadAsync(Uri target, string staged, long received, long length, CancellationToken ct)
    {
        if (received < length)
        {
            await using var file = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            file.Position = received;
            using var request = new HttpRequestMessage(HttpMethod.Put, target)
            {
                Content = new StreamContent(file)
            };
            request.Content.Headers.ContentType = new(RevisionMime);
            request.Content.Headers.ContentLength = length - received;
            request.Content.Headers.ContentRange = new(received, length - 1, length);
            try
            {
                var response = await SendAsync(request, ct);
                if ((int)response.StatusCode < 500 && response.StatusCode != HttpStatusCode.RequestTimeout)
                    return response;
                response.Dispose();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
            {
                // Ask how many bytes Google retained before reopening the staged file.
            }
        }
        using var check = new HttpRequestMessage(HttpMethod.Put, target) { Content = new ByteArrayContent([]) };
        check.Content.Headers.ContentRange = new ContentRangeHeaderValue(length);
        return await SendAsync(check, ct);
    }

    private static Uri UploadLocation(Uri? location)
    {
        if (location is null || !location.IsAbsoluteUri || location.Scheme != Uri.UriSchemeHttps ||
            location.IdnHost != "www.googleapis.com" || location.Port != 443 || location.UserInfo.Length != 0 ||
            location.AbsolutePath != "/upload/drive/v3/files" || location.Fragment.Length != 0 ||
            location.Query.Split(['?', '&']).Count(pair => pair.StartsWith("upload_id=", StringComparison.Ordinal)
                && pair.Length > "upload_id=".Length) != 1)
            throw new IOException("Google Drive returned an invalid upload session. No project data was sent.");
        return location;
    }

    private static long BytesReceived(HttpResponseMessage response, long length)
    {
        if (!response.Headers.TryGetValues("Range", out var range)) return 0;
        var values = range.ToArray();
        const string prefix = "bytes=0-";
        if (values is not [var value] || !value.StartsWith(prefix, StringComparison.Ordinal) ||
            !long.TryParse(value.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var last) ||
            last < 0 || last >= length)
            throw new IOException("Google Drive returned an invalid upload progress range.");
        return last + 1;
    }

    private async Task<Stream> OpenDownloadAsync(string id, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + "files/" + id + "?alt=media");
        var response = await SendAsync(request, ct);
        try
        {
            RequireSuccess(response);
            return new DriveReadStream(await response.Content.ReadAsStreamAsync(ct), response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private sealed class DriveReadStream(Stream input, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => input.CanRead;
        public override bool CanSeek => input.CanSeek;
        public override bool CanWrite => false;
        public override long Length => input.Length;
        public override long Position { get => input.Position; set => input.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => input.ReadAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => input.Seek(offset, origin);
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) response.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class DriveFolder(GoogleDriveSyncStorage drive, string id, string root) : IUserSyncFolder
    {
        private const string Extension = ".nvsync";
        private readonly ConcurrentDictionary<string, string> staging = new(StringComparer.Ordinal);
        private readonly object listingGate = new();
        private volatile IReadOnlyDictionary<string, DriveFile> revisions = new Dictionary<string, DriveFile>(StringComparer.Ordinal);

        public async Task<IReadOnlyList<string>> GetFilesAsync(string directory, CancellationToken ct)
        {
            if (directory != root) throw new IOException("The requested folder does not belong to this sync project.");
            var folder = Project(await drive.GetFileAsync(id, FolderFields, ct));
            if (folder.Id != id) throw new IOException("Google Drive returned a different sync project folder.");
            // Drive's name search matches prefixes, so check the revision suffix locally.
            var files = await drive.ListFilesAsync($"trashed = false and '{id}' in parents",
                RevisionFields, ct);
            var next = new Dictionary<string, DriveFile>(StringComparer.Ordinal);
            foreach (var file in files.Where(file => IsRevisionName(file.Name)))
            {
                if (file.MimeType != RevisionMime || !next.TryAdd(file.Name, file))
                    throw new IOException("Google Drive has incompatible or duplicate revision files. Resolve them in Drive before syncing.");
            }
            lock (listingGate) revisions = next;
            return next.Keys.Select(name => Path.Combine(root, name)).ToArray();
        }

        public Task<UserSyncFileStamp?> GetFileStampAsync(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var file = Revision(path);
            return Task.FromResult<UserSyncFileStamp?>(file.ModifiedTime is { } modified && TryLength(file, out var size)
                ? new UserSyncFileStamp(size, modified.UtcDateTime) { FileId = file.Id, Version = file.Version }
                : null);
        }

        public async Task<Stream> OpenReadAsync(string path, CancellationToken ct)
        {
            var name = Name(path);
            if (!revisions.ContainsKey(name)) await GetFilesAsync(root, ct);
            return await drive.OpenDownloadAsync(Revision(path).Id, ct);
        }

        public async Task StageAsync(string path, Func<Stream, CancellationToken, Task> write, CancellationToken ct)
        {
            _ = Name(path);
            var local = Path.Combine(Path.GetTempPath(), $".novalist-drive-{Guid.NewGuid():N}");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var file = new FileStream(local, options);
            try
            {
                await using (file)
                {
                    await write(file, ct);
                    await file.FlushAsync(ct);
                }
                if (!staging.TryAdd(path, local))
                    throw new IOException("The Google Drive upload is already being staged.");
            }
            catch
            {
                File.Delete(local);
                throw;
            }
        }

        public async Task MoveAsync(string source, string destination, CancellationToken ct)
        {
            var name = Name(destination);
            if (!IsRevisionName(name) || !staging.TryGetValue(source, out var local))
                throw new IOException("There is no staged Google Drive revision to upload.");
            if (revisions.ContainsKey(name)) throw new IOException("That Google Drive revision was already published.");
            var uploaded = await drive.UploadRevisionAsync(id, name, local, ct);
            if (uploaded.Name != name || uploaded.MimeType != RevisionMime ||
                !TryLength(uploaded, out var size) || size != new FileInfo(local).Length)
                throw new IOException("Google Drive could not confirm the uploaded revision.");
            lock (listingGate)
            {
                if (revisions.TryGetValue(name, out var existing) && uploaded.Id != existing.Id)
                    throw new IOException("That Google Drive revision was also uploaded by another device.");
                revisions = new Dictionary<string, DriveFile>(revisions, StringComparer.Ordinal) { [name] = uploaded };
            }
        }

        public Task DeleteAsync(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (staging.TryRemove(path, out var local)) File.Delete(local);
            return Task.CompletedTask;
        }

        private DriveFile Revision(string path)
        {
            if (revisions.TryGetValue(Name(path), out var file)) return file;
            throw new FileNotFoundException("The Google Drive revision is missing. Sync again to refresh the revision list.");
        }

        private string Name(string path)
        {
            if (Path.GetDirectoryName(path) != root)
                throw new IOException("The requested file does not belong to this sync project.");
            return Path.GetFileName(path);
        }

        private static bool IsRevisionName(string name)
        {
            const int idLength = 32;
            return name is not null && name.Length == idLength + Extension.Length &&
                name.EndsWith(Extension, StringComparison.Ordinal) &&
                Guid.TryParseExact(name.AsSpan(0, idLength), "N", out var revision) &&
                name.StartsWith(revision.ToString("N"), StringComparison.Ordinal);
        }

        private static bool TryLength(DriveFile file, out long length) =>
            long.TryParse(file.Size, NumberStyles.None, CultureInfo.InvariantCulture, out length) && length > 0;
    }
}
