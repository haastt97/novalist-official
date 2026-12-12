using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Novalist.Sync.Client.UserSync;

public sealed record GoogleDriveSyncProject(string Id, string Name);
public sealed record GoogleDriveUser(string Id, string Email);

/// <summary>Novalist project revisions in a user-visible folder in Google Drive.</summary>
public sealed partial class GoogleDriveSyncStorage(HttpClient http, Func<CancellationToken, Task<string>> accessToken)
{
    private const string Api = "https://www.googleapis.com/drive/v3/";
    private const string UploadEndpoint = "https://www.googleapis.com/upload/drive/v3/files";
    private const string FolderMime = "application/vnd.google-apps.folder";
    private const string RevisionMime = "application/octet-stream";
    private const string ProjectMarker = "novalistSyncProject";
    private const string MarkerVersion = "1";
    private const string FolderFields = "id,name,mimeType,appProperties,trashed";
    private const string RevisionFields = "id,name,mimeType,size,modifiedTime,version";

    public async Task<IReadOnlyList<GoogleDriveSyncProject>> ListProjectsAsync(CancellationToken ct)
    {
        var files = await ListFilesAsync(
            $"trashed = false and mimeType = '{FolderMime}' and appProperties has {{ key='{ProjectMarker}' and value='{MarkerVersion}' }}",
            FolderFields, ct);
        return files.Select(Project).ToArray();
    }

    public Task<string> ReserveProjectFolderAsync(CancellationToken ct) => GenerateIdAsync(ct);

    public async Task<GoogleDriveSyncProject> EnsureProjectFolderAsync(string id, string name, CancellationToken ct)
    {
        CheckId(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();
        using var request = new HttpRequestMessage(HttpMethod.Post, WithFields(Api + "files", FolderFields))
        {
            Content = JsonContent.Create(new DriveWrite(id, name, FolderMime,
                AppProperties: new() { [ProjectMarker] = MarkerVersion }), GoogleDriveJson.Default.DriveWrite)
        };
        var created = await CompleteCreateAsync(id,
            () => SendAsync(request, GoogleDriveJson.Default.DriveFile, ct), FolderFields, ct);
        return Project(created);
    }

    public IUserSyncStore OpenProject(string id)
    {
        CheckId(id);
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Novalist-GoogleDrive", id));
        return new FolderUserSyncStore(root, new DriveFolder(this, id, root));
    }

    public async Task<GoogleDriveUser> GetUserAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, WithFields(Api + "about", "user(permissionId,emailAddress)"));
        var about = await SendAsync(request, GoogleDriveJson.Default.DriveAbout, ct);
        if (string.IsNullOrWhiteSpace(about.User?.PermissionId) || string.IsNullOrWhiteSpace(about.User.EmailAddress))
            throw new IOException("Google Drive did not return the signed-in account. Sign in again and retry.");
        return new(about.User.PermissionId, about.User.EmailAddress);
    }

    private async Task<IReadOnlyList<DriveFile>> ListFilesAsync(string filter, string fields, CancellationToken ct)
    {
        var url = $"{Api}files?corpora=user&spaces=drive&pageSize=1000&q={Uri.EscapeDataString(filter)}" +
            $"&fields={Uri.EscapeDataString($"nextPageToken,incompleteSearch,files({fields})")}";
        var files = new List<DriveFile>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                cursor is null ? url : $"{url}&pageToken={Uri.EscapeDataString(cursor)}");
            var page = await SendAsync(request, GoogleDriveJson.Default.DriveList, ct);
            if (page.IncompleteSearch || page.Files is null)
                throw new IOException("Google Drive returned an incomplete list. Retry before making sync changes.");
            foreach (var file in page.Files)
            {
                CheckId(file.Id);
                if (!ids.Add(file.Id))
                    throw new IOException("The Google Drive listing changed while it was loading. Retry to refresh it.");
                files.Add(file);
            }
            cursor = page.NextPageToken is { Length: > 0 } next ? next : null;
            if (cursor is not null && !tokens.Add(cursor))
                throw new IOException("Google Drive repeated a page in the listing. Retry to refresh it.");
        } while (cursor is not null);
        return files;
    }

    private async Task<string> GenerateIdAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + "files/generateIds?count=1&space=drive");
        var reply = await SendAsync(request, GoogleDriveJson.Default.DriveIds, ct);
        if (reply.Ids is not [var id])
            throw new IOException("Google Drive did not reserve a file ID.");
        CheckId(id);
        return id;
    }

    private async Task<DriveFile> GetFileAsync(string id, string fields, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, WithFields(Api + "files/" + id, fields));
        return await SendAsync(request, GoogleDriveJson.Default.DriveFile, ct);
    }

    private async Task<DriveFile> CompleteCreateAsync(string id, Func<Task<DriveFile>> create, string fields, CancellationToken ct)
    {
        DriveFile file;
        try { file = await create(); }
        catch (Exception error) when (!ct.IsCancellationRequested && UncertainWrite(error))
        {
            // Drive's reserved ID gives an interrupted create one stable lookup.
            file = await GetFileAsync(id, fields, ct);
        }
        if (file.Id != id) throw new IOException("Google Drive returned a different file ID for the upload.");
        return file;
    }

    private static bool UncertainWrite(Exception error) =>
        error is HttpRequestException or OperationCanceledException ||
        error is DriveHttpException { Status: HttpStatusCode.Conflict or HttpStatusCode.RequestTimeout } ||
        error is DriveHttpException response && (int)response.Status >= 500;

    private async Task<T> SendAsync<T>(HttpRequestMessage request, JsonTypeInfo<T> type, CancellationToken ct)
    {
        using var response = await SendAsync(request, ct);
        return await ReadJsonAsync(response, type, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var token = await accessToken(ct);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, CancellationToken ct)
    {
        RequireSuccess(response);
        try
        {
            await using var content = await response.Content.ReadAsStreamAsync(ct);
            return await JsonSerializer.DeserializeAsync(content, type, ct)
                ?? throw new IOException("Google Drive returned an empty response.");
        }
        catch (JsonException error)
        {
            throw new IOException("Google Drive returned an unreadable response.", error);
        }
    }

    private static void RequireSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode) throw new DriveHttpException(response.StatusCode);
    }

    private static string WithFields(string url, string fields) => $"{url}?fields={Uri.EscapeDataString(fields)}";

    private static GoogleDriveSyncProject Project(DriveFile file)
    {
        CheckId(file.Id);
        if (file.MimeType != FolderMime || file.Trashed ||
            file.AppProperties?.GetValueOrDefault(ProjectMarker) != MarkerVersion || string.IsNullOrWhiteSpace(file.Name))
            throw new IOException("The selected Google Drive folder is not an active Novalist sync project.");
        return new(file.Id, file.Name);
    }

    private static void CheckId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 256 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new IOException("Google Drive returned an invalid file ID.");
    }

    private sealed class DriveHttpException(HttpStatusCode status)
        : IOException(status switch
        {
            HttpStatusCode.Unauthorized => "Google Drive sign-in has expired. Sign in again and retry.",
            HttpStatusCode.Forbidden => "Google Drive blocked this operation. Check account access or storage limits.",
            HttpStatusCode.NotFound => "Google Drive could not find the sync project or revision. Reopen it from your Drive project list.",
            _ => $"Google Drive returned HTTP {(int)status}. Retry the sync operation."
        })
    {
        internal HttpStatusCode Status { get; } = status;
    }
}

internal sealed record DriveFile(string Id, string Name, string MimeType, bool Trashed,
    Dictionary<string, string>? AppProperties, string? Size, DateTimeOffset? ModifiedTime, string? Version);
internal sealed record DriveWrite(string Id, string Name, string MimeType, string[]? Parents = null,
    Dictionary<string, string>? AppProperties = null);
internal sealed record DriveList(DriveFile[]? Files, bool IncompleteSearch, string? NextPageToken);
internal sealed record DriveIds(string[]? Ids);
internal sealed record DriveAbout(DriveAboutUser? User);
internal sealed record DriveAboutUser(string? PermissionId, string? EmailAddress);

[JsonSerializable(typeof(DriveFile))]
[JsonSerializable(typeof(DriveWrite))]
[JsonSerializable(typeof(DriveList))]
[JsonSerializable(typeof(DriveIds))]
[JsonSerializable(typeof(DriveAbout))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class GoogleDriveJson : JsonSerializerContext;
