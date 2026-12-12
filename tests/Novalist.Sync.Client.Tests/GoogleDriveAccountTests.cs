using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Novalist.Sync.Client.UserSync;
using Xunit;

namespace Novalist.Sync.Client.Tests;

public sealed partial class GoogleDriveAccountTests
{
    [Fact]
    public async Task BrowserCallbackRequiresStateAndExchangesPkceWithoutPersistingTheAccessToken()
    {
        using var browser = new HttpClient();
        using var handler = new GoogleOAuthTransport();
        using var transport = new HttpClient(handler);
        var secrets = new Credentials();
        var account = new GoogleDriveAccount(secrets, async (address, ct) =>
        {
            Assert.Equal("https://accounts.google.com/o/oauth2/v2/auth", address.GetLeftPart(UriPartial.Path));
            var query = HttpUtility.ParseQueryString(address.Query);
            Assert.Equal("https://www.googleapis.com/auth/drive.file", query["scope"]);
            Assert.Equal("S256", query["code_challenge_method"]);
            Assert.Equal("offline", query["access_type"]);
            handler.ExpectedChallenge = query["code_challenge"];
            var callback = Assert.IsType<string>(query["redirect_uri"]);
            using var invalid = await browser.GetAsync(callback + "?state=incorrect&code=wrong", ct);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var valid = await browser.GetAsync(callback + "?code=fixture-code&state=" + query["state"], ct);
            valid.EnsureSuccessStatusCode();
        }, "desktop-client", transport: transport);
        var ct = TestContext.Current.CancellationToken;

        Assert.True(account.IsConfigured);
        Assert.Null(await account.GetUserAsync(ct));
        var user = await account.ConnectAsync(ct);
        Assert.Equal(new GoogleDriveUser("fixture-user", "writer@example.test"), user);
        Assert.Contains("fixture-refresh", Assert.Single(secrets.Stored.Values));
        Assert.DoesNotContain("fixture-access", Assert.Single(secrets.Stored.Values));

        var restarted = new GoogleDriveAccount(secrets,
            (_, _) => throw new InvalidOperationException("Refresh should not open a second browser."),
            "desktop-client", transport: transport);
        Assert.Equal(user, await restarted.GetUserAsync(ct));
        Assert.Equal(user, await restarted.Open(user.Id).GetUserAsync(ct));
        Assert.Equal(1, handler.RefreshRequests);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Open("different-account").GetUserAsync(ct));
        await restarted.DisconnectAsync(ct);
        Assert.Empty(secrets.Stored);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Open(user.Id).GetUserAsync(ct));
    }

    [Fact]
    public async Task DecliningConsentDoesNotStoreCredentials()
    {
        using var browser = new HttpClient();
        var secrets = new Credentials();
        var account = new GoogleDriveAccount(secrets, async (address, ct) =>
        {
            var query = HttpUtility.ParseQueryString(address.Query);
            using var cancelled = await browser.GetAsync(query["redirect_uri"] + "?error=access_denied&state=" + query["state"], ct);
            cancelled.EnsureSuccessStatusCode();
        }, "desktop-client");

        await Assert.ThrowsAsync<InvalidOperationException>(() => account.ConnectAsync(TestContext.Current.CancellationToken));
        Assert.Empty(secrets.Stored);
    }

    private sealed class Credentials : ICollaborationCredentials
    {
        public Dictionary<string, string> Stored { get; } = [];
        public Task<string?> ReadAsync(string key, CancellationToken ct) => Task.FromResult(Stored.GetValueOrDefault(key));
        public Task WriteAsync(string key, string value, CancellationToken ct)
        {
            Stored[key] = value;
            return Task.CompletedTask;
        }
        public Task RemoveAsync(string key, CancellationToken ct)
        {
            Stored.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class GoogleOAuthTransport : HttpMessageHandler
    {
        public string? ExpectedChallenge { get; set; }
        public Func<CancellationToken, Task>? BeforeAuthorizationReply { get; set; }
        public int RefreshRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsoluteUri == "https://oauth2.googleapis.com/token")
            {
                var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                Assert.Equal("desktop-client", form["client_id"]);
                if (form["grant_type"] == "authorization_code")
                {
                    Assert.Equal("fixture-code", form["code"]);
                    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Assert.IsType<string>(form["code_verifier"])));
                    Assert.Equal(ExpectedChallenge, Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
                    if (BeforeAuthorizationReply is { } beforeReply)
                        await beforeReply(ct);
                    return Reply("""{"access_token":"fixture-access","refresh_token":"fixture-refresh","expires_in":3600}""");
                }
                ++RefreshRequests;
                Assert.Equal("refresh_token", form["grant_type"]);
                Assert.Equal("fixture-refresh", form["refresh_token"]);
                return Reply("""{"access_token":"fixture-access","expires_in":3600}""");
            }
            Assert.Equal("https://www.googleapis.com/drive/v3/about", request.RequestUri.GetLeftPart(UriPartial.Path));
            Assert.Equal("fixture-access", request.Headers.Authorization?.Parameter);
            return Reply("""{"user":{"permissionId":"fixture-user","emailAddress":"writer@example.test"}}""");
        }

        private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
