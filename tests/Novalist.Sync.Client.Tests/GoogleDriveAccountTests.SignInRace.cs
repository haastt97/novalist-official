using System.Web;
using Novalist.Sync.Client.UserSync;
using Xunit;

namespace Novalist.Sync.Client.Tests;

public sealed partial class GoogleDriveAccountTests
{
    [Fact]
    public async Task ReadingAndDisconnectingTheCurrentAccountWorksWhileABrowserSignInIsPending()
    {
        var ct = TestContext.Current.CancellationToken;
        using var browser = new HttpClient();
        using var handler = new GoogleOAuthTransport();
        using var transport = new HttpClient(handler);
        using var abandonBrowser = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var browserOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secrets = new Credentials();
        var leaveBrowserOpen = false;
        var account = new GoogleDriveAccount(secrets, async (address, browserToken) =>
        {
            if (!leaveBrowserOpen)
            {
                await CompleteGoogleBrowserAsync(browser, handler, address, browserToken);
                return;
            }
            browserOpened.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, browserToken);
        }, "desktop-client", transport: transport);
        var existing = await account.ConnectAsync(ct);

        leaveBrowserOpen = true;
        var pending = account.ConnectAsync(abandonBrowser.Token);
        try
        {
            await browserOpened.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(existing, await account.GetUserAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct));
            await account.DisconnectAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(pending.IsCompleted);
            Assert.Empty(secrets.Stored);
            Assert.Null(await account.GetUserAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally
        {
            await abandonBrowser.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
    }

    [Fact]
    public async Task AuthorizationResponseArrivingAfterDisconnectCannotRestoreCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        using var browser = new HttpClient();
        using var handler = new GoogleOAuthTransport();
        using var transport = new HttpClient(handler);
        using var cancelSignIn = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var awaitingToken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowTokenReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secrets = new Credentials();
        var account = new GoogleDriveAccount(secrets, (address, browserToken) =>
            CompleteGoogleBrowserAsync(browser, handler, address, browserToken), "desktop-client", transport: transport);
        var existing = await account.ConnectAsync(ct);
        Assert.Single(secrets.Stored);

        handler.BeforeAuthorizationReply = async token =>
        {
            awaitingToken.SetResult();
            await allowTokenReply.Task.WaitAsync(token);
        };
        var pending = account.ConnectAsync(cancelSignIn.Token);
        try
        {
            await awaitingToken.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await account.DisconnectAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Empty(secrets.Stored);

            allowTokenReply.SetResult();
            var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(
                () => pending.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Contains("disconnected during sign-in", cancelled.Message);
            Assert.Empty(secrets.Stored);
            Assert.Null(await account.GetUserAsync(ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => account.Open(existing.Id).GetUserAsync(ct));
        }
        finally
        {
            await cancelSignIn.CancelAsync();
            try { await pending; }
            catch (OperationCanceledException) { }
        }
    }

    private static async Task CompleteGoogleBrowserAsync(
        HttpClient browser, GoogleOAuthTransport handler, Uri authorization, CancellationToken ct)
    {
        var query = HttpUtility.ParseQueryString(authorization.Query);
        handler.ExpectedChallenge = query["code_challenge"];
        var callback = Assert.IsType<string>(query["redirect_uri"]);
        using var response = await browser.GetAsync(callback + "?code=fixture-code&state=" + query["state"], ct);
        response.EnsureSuccessStatusCode();
    }
}
