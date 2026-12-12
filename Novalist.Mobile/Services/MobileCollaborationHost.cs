using System.Text.Json;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Authentication;
using Microsoft.Maui.Storage;
using Novalist.Backend;
using Novalist.Sync.Client;

namespace Novalist.Mobile.Services;

public sealed class MobileCollaborationHost(Func<object, CancellationToken, Task<JsonElement>> documents) : ICollaborationHost
{
    public IHostedSignInBrowser SignInBrowser { get; } = new MobileSignInBrowser();

    public async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (method == "collaboration/documents") return await documents(parameters, ct);
        if (method is "collaboration/icloudList" or "collaboration/icloudPrepareRead" or "collaboration/icloudCommit")
            return await RequestICloudRevisionsAsync(method, parameters, ct).ConfigureAwait(false);
        if (method == "collaboration/icloudFolder")
        {
#if IOS && NOVALIST_ICLOUD_DOCUMENTS
            var folder = await ICloudDriveFolder.ResolveAsync(ct).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(new { path = folder.Path, accountId = folder.AccountId });
#elif IOS
            throw new InvalidOperationException("This build cannot access Novalist’s iCloud Drive folder. Install a build signed for Novalist’s iCloud container.");
#else
            throw new PlatformNotSupportedException("iCloud Drive sync uses the Apple Account on an Apple device.");
#endif
        }
        if (method != "collaboration/credentials") throw new InvalidOperationException("Unknown mobile collaboration operation.");
        var request = JsonSerializer.SerializeToElement(parameters);
        var key = request.GetProperty("key").GetString();
        if (string.IsNullOrEmpty(key) || key.Length > 512) throw new InvalidDataException("Invalid credential key.");
        key = "collaboration:" + key;
        string? result = null;
        switch (request.GetProperty("action").GetString())
        {
            case "read": result = await SecureStorage.Default.GetAsync(key); break;
            case "write":
                var value = request.GetProperty("value").GetString() ?? throw new InvalidDataException("Missing credential.");
                await SecureStorage.Default.SetAsync(key, value);
                break;
            case "remove": SecureStorage.Default.Remove(key); break;
            default: throw new InvalidDataException("Unknown credential operation.");
        }
        return JsonSerializer.SerializeToElement(result);
    }

    private static async Task<JsonElement> RequestICloudRevisionsAsync(string method, object parameters, CancellationToken ct)
    {
#if IOS && NOVALIST_ICLOUD_DOCUMENTS
        var request = JsonSerializer.SerializeToElement(parameters);
        var accountId = ICloudArgument(request, "accountId");
        if (method == "collaboration/icloudList")
        {
            var folder = request.GetProperty("projectFolder").GetString();
            return JsonSerializer.SerializeToElement(await ICloudDriveFolder.ListAsync(accountId, folder, ct).ConfigureAwait(false));
        }
        var project = ICloudArgument(request, "projectFolder");
        var revision = ICloudArgument(request, "revisionName");
        if (method == "collaboration/icloudPrepareRead")
            return JsonSerializer.SerializeToElement(await ICloudDriveFolder.PrepareReadAsync(accountId, project, revision, ct).ConfigureAwait(false));
        await ICloudDriveFolder.CommitAsync(accountId, project, revision, ICloudArgument(request, "stagedPath"), ct).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement<object?>(null);
#elif IOS
        await Task.CompletedTask;
        throw new InvalidOperationException("This build cannot access Novalist’s iCloud Drive folder. Install a build signed for Novalist’s iCloud container.");
#else
        await Task.CompletedTask;
        throw new PlatformNotSupportedException("iCloud Drive sync uses the Apple Account on an Apple device.");
#endif
    }

#if IOS && NOVALIST_ICLOUD_DOCUMENTS
    private static string ICloudArgument(JsonElement request, string name) => request.GetProperty(name).GetString() is { Length: > 0 and <= 4096 } value
        ? value : throw new InvalidDataException("A required iCloud sync parameter is invalid.");
#endif
}

internal static class MobileAppIdentity
{
#if ANDROID && NOVALIST_FORK
    public const string CallbackScheme = "com.novalist.fork";
#else
    public const string CallbackScheme = "com.novalist.app";
#endif
}

internal sealed class MobileSignInBrowser : IHostedSignInBrowser
{
    public Uri RedirectUri { get; } = new($"{MobileAppIdentity.CallbackScheme}:/oauth/callback");

    public async Task<string> AuthenticateAsync(Uri authorizationUrl, CancellationToken ct)
    {
        var result = await MainThread.InvokeOnMainThreadAsync(() => WebAuthenticator.Default.AuthenticateAsync(
            new WebAuthenticatorOptions { Url = authorizationUrl, CallbackUrl = RedirectUri }, ct));
        return RedirectUri.AbsoluteUri + "?" + string.Join("&", result.Properties.Select(pair =>
            Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
    }
}
