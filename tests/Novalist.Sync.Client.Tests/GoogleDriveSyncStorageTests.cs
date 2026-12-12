using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Novalist.Sync.Client.UserSync;
using Novalist.Tests.Support;
using Xunit;

namespace Novalist.Sync.Client.Tests;

public sealed class GoogleDriveSyncStorageTests
{
    private const string FolderId = "directory_1";
    private const string UploadId = "media_1";
    private const string Session = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=session_1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CreatesVisibleProjectFoldersAndListsEveryPageForTheSelectedAccount()
    {
        var pages = new List<string>();
        using var handler = new DriveHandler(async (request, ct) =>
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath.EndsWith("/about", StringComparison.Ordinal))
            {
                Assert.Contains("user(permissionId,emailAddress)", Uri.UnescapeDataString(url.Query));
                return Json(new { user = new { permissionId = "account_42", emailAddress = "writer@example.test" } });
            }
            if (url.AbsolutePath.EndsWith("/generateIds", StringComparison.Ordinal))
                return Json(new { ids = new[] { FolderId } });
            Assert.Equal("/drive/v3/files", url.AbsolutePath);
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal(FolderId, body.GetProperty("id").GetString());
                Assert.Equal("My novel", body.GetProperty("name").GetString());
                Assert.Equal("application/vnd.google-apps.folder", body.GetProperty("mimeType").GetString());
                Assert.Equal("1", body.GetProperty("appProperties").GetProperty("novalistSyncProject").GetString());
                Assert.False(body.TryGetProperty("parents", out _));
                return Json(Folder());
            }

            var query = Uri.UnescapeDataString(url.Query);
            Assert.Contains("corpora=user&spaces=drive", query);
            Assert.Contains("trashed = false", query);
            Assert.Contains("appProperties has { key='novalistSyncProject' and value='1' }", query);
            pages.Add(url.Query);
            return pages.Count switch
            {
                1 => Json(new { files = new[] { Folder() }, nextPageToken = "page +1=" }),
                2 => Json(new { files = Array.Empty<object>(), nextPageToken = "page-2" }),
                3 => Json(new { files = new[] { Folder("directory_2", "Other novel") } }),
                _ => throw new InvalidOperationException("Unexpected page.")
            };
        });
        using var http = new HttpClient(handler);
        var drive = Open(http);
        Assert.Equal(new GoogleDriveUser("account_42", "writer@example.test"), await drive.GetUserAsync(Ct));
        var projectId = await drive.ReserveProjectFolderAsync(Ct);
        Assert.Equal(new GoogleDriveSyncProject(FolderId, "My novel"), await drive.EnsureProjectFolderAsync(projectId, " My novel ", Ct));
        Assert.Equal([new GoogleDriveSyncProject(FolderId, "My novel"), new("directory_2", "Other novel")],
            await drive.ListProjectsAsync(Ct));
        Assert.Contains("pageToken=page%20%2B1%3D", pages[1]);
        Assert.Contains("pageToken=page-2", pages[2]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusesPartialOrRepeatedPages(bool incomplete)
    {
        using var handler = new DriveHandler((_, _) => Task.FromResult(Json(
            new { files = Array.Empty<object>(), incompleteSearch = incomplete, nextPageToken = "repeat" })));
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<IOException>(() => Open(http).ListProjectsAsync(Ct));
        Assert.Contains(incomplete ? "incomplete list" : "repeated a page", error.Message);
        Assert.Equal(incomplete ? 1 : 2, handler.Requests);
    }

    [Fact]
    public async Task ResumesARevisionUploadAndReopensTheSameCheckpointOnAnotherDevice()
    {
        using var handler = new RevisionDrive { ResumeAfter = 15 };
        using var http = new HttpClient(handler);
        var drive = Open(http);
        var first = drive.OpenProject(FolderId);
        using var archive = await WriteCheckpointAsync();
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        archive.Position = 0;
        await first.PublishAsync(revision, archive, Ct);
        Assert.Equal([0, 15], handler.UploadOffsets);
        Assert.Equal($"{revision.Id:N}.nvsync", handler.UploadName);
        await using (var current = await first.OpenAsync(revision.Id, Ct))
        {
            Assert.Equal(archive.ToArray(), await ReadAsync(current));
        }

        var second = drive.OpenProject(FolderId);
        Assert.Equal(revision, Assert.Single(await second.ListAsync(Ct)));
        await using var received = await second.OpenAsync(revision.Id, Ct);
        Assert.Equal(archive.ToArray(), await ReadAsync(received));
        archive.Position = 0;
        await second.PublishAsync(revision, archive, Ct);
        Assert.Equal(2, handler.UploadOffsets.Count);
    }

    [Fact]
    public async Task ACompetingRevisionNameDoesNotSilentlyChooseOneFile()
    {
        using var handler = new RevisionDrive();
        using var http = new HttpClient(handler);
        var drive = Open(http);
        using var archive = await WriteCheckpointAsync();
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        archive.Position = 0;
        await drive.OpenProject(FolderId).PublishAsync(revision, archive, Ct);
        handler.DuplicateFile = true;
        var error = await Assert.ThrowsAsync<IOException>(() => drive.OpenProject(FolderId).ListAsync(Ct));
        Assert.Contains("duplicate revision files", error.Message);
    }

    [Fact]
    public async Task RecoversALostUploadReplyByCheckingTheSameSession()
    {
        using var handler = new RevisionDrive { LoseUploadReply = true };
        using var http = new HttpClient(handler);
        var store = Open(http).OpenProject(FolderId);
        using var archive = await WriteCheckpointAsync();
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        archive.Position = 0;
        await store.PublishAsync(revision, archive, Ct);
        Assert.Equal([0], handler.UploadOffsets);
        Assert.Equal(1, handler.StatusQueries);
        Assert.Equal(revision, Assert.Single(await store.ListAsync(Ct)));
    }

    [Theory]
    [InlineData("https://example.test/upload/drive/v3/files?upload_id=session")]
    [InlineData("https://www.googleapis.com:8443/upload/drive/v3/files?upload_id=session")]
    [InlineData("http://www.googleapis.com/upload/drive/v3/files?upload_id=session")]
    [InlineData("https://www.googleapis.com/another/path?upload_id=session")]
    public async Task RejectsUnexpectedUploadDestinationsBeforeTransmittingProjectBytes(string location)
    {
        using var handler = new RevisionDrive { Location = location };
        using var http = new HttpClient(handler);
        using var archive = await WriteCheckpointAsync();
        var revision = await UserSyncCheckpoint.DescribeAsync(archive, null, Ct);
        archive.Position = 0;
        var error = await Assert.ThrowsAsync<IOException>(() => Open(http).OpenProject(FolderId).PublishAsync(revision, archive, Ct));
        Assert.Contains("invalid upload session", error.Message);
        Assert.Empty(handler.UploadOffsets);
    }

    private static GoogleDriveSyncStorage Open(HttpClient http) => new(http, _ => Task.FromResult("test-drive-token"));

    private static object Folder(string id = FolderId, string name = "My novel") => new
    {
        id,
        name,
        mimeType = "application/vnd.google-apps.folder",
        appProperties = new { novalistSyncProject = "1" }
    };

    private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

    private static async Task<MemoryStream> WriteCheckpointAsync()
    {
        var directory = Directory.CreateTempSubdirectory("novalist-drive-test-").FullName;
        const string manifest = ".novalist/project.json";
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, ".novalist"));
            await File.WriteAllTextAsync(Path.Combine(directory, manifest), """{"name":"My novel","books":[]}""", Ct);
            var result = new MemoryStream();
            await ProjectCheckpoint.CreateAsync(directory, result, () => [manifest], Ct);
            return result;
        }
        finally { TestFiles.DeleteTree(directory); }
    }

    private static async Task<byte[]> ReadAsync(Stream input)
    {
        using var result = new MemoryStream();
        await input.CopyToAsync(result, Ct);
        return result.ToArray();
    }

    private sealed class DriveHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Assert.Equal("www.googleapis.com", request.RequestUri!.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("test-drive-token", request.Headers.Authorization?.Parameter);
            return send(request, ct);
        }
    }

    private sealed class RevisionDrive : HttpMessageHandler
    {
        private readonly MemoryStream bytes = new();
        private long length;
        internal int ResumeAfter { get; init; }
        internal bool LoseUploadReply { get; init; }
        internal bool DuplicateFile { get; set; }
        internal string Location { get; init; } = Session;
        internal string? UploadName { get; private set; }
        internal List<long> UploadOffsets { get; } = [];
        internal int StatusQueries { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            Assert.Equal("www.googleapis.com", url.Host);
            Assert.Equal("test-drive-token", request.Headers.Authorization?.Parameter);
            if (url.AbsolutePath == "/drive/v3/files/" + FolderId) return Json(Folder());
            if (url.AbsolutePath == "/drive/v3/files/generateIds") return Json(new { ids = new[] { UploadId } });
            if (url.AbsolutePath == "/drive/v3/files")
            {
                var query = Uri.UnescapeDataString(url.Query);
                Assert.Contains($"'{FolderId}' in parents", query);
                Assert.DoesNotContain("name contains", query);
                return Json(new
                {
                    files = bytes.Length == 0 || bytes.Length != length ? [] : DuplicateFile
                        ? new[] { Revision(UploadId), Revision("duplicate") }
                        : new[] { Revision(UploadId) }
                });
            }
            if (url.AbsolutePath == "/drive/v3/files/" + UploadId)
            {
                Assert.Equal("?alt=media", url.Query);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes.ToArray()) };
            }
            Assert.Equal("/upload/drive/v3/files", url.AbsolutePath);
            if (request.Method == HttpMethod.Post)
            {
                length = long.Parse(Assert.Single(request.Headers.GetValues("X-Upload-Content-Length")),
                    System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal("application/octet-stream", Assert.Single(request.Headers.GetValues("X-Upload-Content-Type")));
                var metadata = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                UploadName = metadata.GetProperty("name").GetString();
                Assert.Equal(UploadId, metadata.GetProperty("id").GetString());
                Assert.Equal(FolderId, Assert.Single(metadata.GetProperty("parents").EnumerateArray()).GetString());
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.Location = new Uri(Location);
                return response;
            }

            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal(new Uri(Session), url);
            var range = request.Content!.Headers.ContentRange!;
            Assert.Equal(length, range.Length);
            if (range.From is not { } start)
            {
                Assert.Equal(length, bytes.Length);
                Assert.Empty(await request.Content.ReadAsByteArrayAsync(ct));
                StatusQueries++;
                return Json(Revision(UploadId));
            }
            Assert.Equal(bytes.Length, start);
            Assert.Equal(length - 1, range.To);
            var buffer = await request.Content.ReadAsByteArrayAsync(ct);
            Assert.Equal(length - start, buffer.LongLength);
            UploadOffsets.Add(start);
            if (ResumeAfter > 0 && start == 0)
            {
                bytes.Write(buffer.AsSpan(0, ResumeAfter));
                var response = new HttpResponseMessage((HttpStatusCode)308);
                response.Headers.Add("Range", $"bytes=0-{ResumeAfter - 1}");
                return response;
            }
            bytes.Write(buffer);
            if (LoseUploadReply) throw new HttpRequestException("The connection closed after the upload completed.");
            return Json(Revision(UploadId));
        }

        private object Revision(string id) => new
        {
            id,
            name = UploadName,
            mimeType = "application/octet-stream",
            size = bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            modifiedTime = "2026-02-01T00:00:00Z"
        };

        protected override void Dispose(bool disposing)
        {
            if (disposing) bytes.Dispose();
            base.Dispose(disposing);
        }
    }
}
