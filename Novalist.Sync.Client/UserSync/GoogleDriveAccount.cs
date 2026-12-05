using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
#if NOVALIST_LOOPBACK_SIGNIN
using Microsoft.AspNetCore.WebUtilities;
#endif

namespace Novalist.Sync.Client.UserSync;

/// <summary>One Google Drive account on this device. Refresh tokens stay in the OS credential store.</summary>
public sealed class GoogleDriveAccount(
    ICollaborationCredentials credentials, Func<Uri, CancellationToken, Task> openBrowser,
    string? clientId, string? clientSecret = null, HttpClient? transport = null)
{
    private const string Credential = "user-sync:google-drive";
    private const string Scope = "https://www.googleapis.com/auth/drive.file";
    private static readonly Uri TokenEndpoint = new("https://oauth2.googleapis.com/token");
    private static readonly HttpClient DefaultTransport = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMinutes(10)
    };
    private readonly HttpClient http = transport ?? DefaultTransport;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim signInGate = new(1, 1);
    private long signOutVersion;
    private string? activeAccount;
    private AccessToken? activeToken;

    private sealed record SavedAccount(string ClientId, GoogleDriveUser User, string RefreshToken);
    private sealed record AccessToken(string Value, DateTimeOffset ExpiresAt);
    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken);

    public bool IsConfigured =>
#if NOVALIST_LOOPBACK_SIGNIN
        !string.IsNullOrWhiteSpace(clientId);
#else
        false;
#endif

    public async Task<GoogleDriveUser?> GetUserAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return (await ReadAsync(ct))?.User; }
        finally { gate.Release(); }
    }

    public async Task<GoogleDriveUser> ConnectAsync(CancellationToken ct)
    {
#if NOVALIST_LOOPBACK_SIGNIN
        if (!IsConfigured) throw new InvalidOperationException("This build needs a Google Drive OAuth client to sign in.");
        var version = Interlocked.Read(ref signOutVersion);
        await signInGate.WaitAsync(ct);
        try
        {
            if (Interlocked.Read(ref signOutVersion) != version)
                throw new OperationCanceledException("Google Drive was disconnected during sign-in.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            ct = timeout.Token;
            await using var callback = await LoopbackSignIn.StartAsync(ct);
            var state = Base64Url(RandomNumberGenerator.GetBytes(32));
            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var challenge = Base64Url(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(verifier)));
            var authorization = new Uri(QueryHelpers.AddQueryString("https://accounts.google.com/o/oauth2/v2/auth",
                new Dictionary<string, string?>
                {
                    ["client_id"] = clientId, ["redirect_uri"] = callback.Address.AbsoluteUri,
                    ["response_type"] = "code", ["scope"] = Scope, ["state"] = state,
                    ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
                    ["access_type"] = "offline", ["prompt"] = "select_account consent"
                }));
            callback.Expect(state);
            await openBrowser(authorization, ct);
            var response = QueryHelpers.ParseQuery(await callback.ReceiveAsync(ct));
            if (response.ContainsKey("error") || !response.TryGetValue("code", out var codes) ||
                codes.Count != 1 || string.IsNullOrWhiteSpace(codes[0]))
                throw new InvalidOperationException("Google Drive sign-in was cancelled or access was declined.");

            var result = await ExchangeAsync(new()
            {
                ["grant_type"] = "authorization_code", ["code"] = codes[0]!,
                ["code_verifier"] = verifier, ["redirect_uri"] = callback.Address.AbsoluteUri
            }, ct);
            var token = ToAccessToken(result);
            if (string.IsNullOrWhiteSpace(result.RefreshToken))
                throw new InvalidOperationException("Google Drive did not grant ongoing access. Sign in again and allow access.");
            var user = await new GoogleDriveSyncStorage(http, _ => Task.FromResult(token.Value)).GetUserAsync(ct);
            var account = new SavedAccount(clientId!, user, result.RefreshToken);
            await gate.WaitAsync(ct);
            try
            {
                if (signOutVersion != version) throw new OperationCanceledException("Google Drive was disconnected during sign-in.");
                await credentials.WriteAsync(Credential, JsonSerializer.Serialize(account), ct);
                activeAccount = user.Id;
                activeToken = token;
                return user;
            }
            finally { gate.Release(); }
        }
        finally { signInGate.Release(); }
#else
        await Task.CompletedTask;
        throw new PlatformNotSupportedException("Google Drive browser sign-in is available in the desktop app.");
#endif
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            await credentials.RemoveAsync(Credential, ct);
            Interlocked.Increment(ref signOutVersion);
            activeAccount = null;
            activeToken = null;
        }
        finally { gate.Release(); }
    }

    public GoogleDriveSyncStorage Open(string accountId) => new(http, ct => AccessAsync(accountId, ct));

    private async Task<string> AccessAsync(string accountId, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var saved = await ReadAsync(ct);
            if (saved?.User.Id != accountId)
                throw new InvalidOperationException("Sign in to the Google account used to set up this sync.");
            if (activeAccount != accountId || activeToken is null || activeToken.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                var result = await ExchangeAsync(new()
                {
                    ["grant_type"] = "refresh_token", ["refresh_token"] = saved.RefreshToken
                }, ct);
                var token = ToAccessToken(result);
                if (!string.IsNullOrWhiteSpace(result.RefreshToken) && result.RefreshToken != saved.RefreshToken)
                    await credentials.WriteAsync(Credential, JsonSerializer.Serialize(saved with { RefreshToken = result.RefreshToken }), ct);
                activeAccount = accountId;
                activeToken = token;
            }
            return activeToken.Value;
        }
        finally { gate.Release(); }
    }

    private async Task<SavedAccount?> ReadAsync(CancellationToken ct)
    {
        if (!IsConfigured) return null;
        var secret = await credentials.ReadAsync(Credential, ct);
        return secret is not null && JsonSerializer.Deserialize<SavedAccount>(secret) is { } account &&
            account.ClientId == clientId && !string.IsNullOrWhiteSpace(account.RefreshToken) ? account : null;
    }

    private async Task<TokenResponse> ExchangeAsync(Dictionary<string, string> fields, CancellationToken ct)
    {
        fields["client_id"] = clientId!;
        if (!string.IsNullOrWhiteSpace(clientSecret)) fields["client_secret"] = clientSecret;
        using var form = new FormUrlEncodedContent(fields);
        using var response = await http.PostAsync(TokenEndpoint, form, ct);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("Google Drive sign-in has expired or was refused. Connect the account again.");
        if (!response.IsSuccessStatusCode)
            throw new IOException("Google Drive sign-in is unavailable. Check your connection and try again.");
        return await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken: ct)
            ?? throw new IOException("Google Drive returned an invalid sign-in response.");
    }

    private static AccessToken ToAccessToken(TokenResponse result)
    {
        if (string.IsNullOrWhiteSpace(result.AccessToken) || result.ExpiresIn <= 0)
            throw new IOException("Google Drive returned an invalid access token.");
        return new(result.AccessToken, DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, result.ExpiresIn - 60)));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
