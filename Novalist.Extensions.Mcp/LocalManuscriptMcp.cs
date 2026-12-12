using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Novalist.Sdk.Automation;

namespace Novalist.Extensions.Mcp;

internal sealed record ManuscriptMcpStatus(bool Running, string? Url = null, string? Book = null, string? Draft = null, bool WriteEnabled = false, string PlanningAccess = "none", bool ProposalsEnabled = false);
internal sealed record ManuscriptMcpConnection(string Url, string Token);

internal sealed class LocalManuscriptMcp(IExtensionAutomationService automation, string hostVersion)
    : IDisposable, IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private Session? _session;
    internal Func<WebApplication, Task> StartServer { get; set; } = static app => app.StartAsync();

    public event Action? Changed;

    public async Task StartAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_session?.Scope.Matches == true) return;
            await StopSessionAsync().ConfigureAwait(false);
            await StartSessionAsync().ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task StartSessionAsync()
    {
        var scope = automation.OpenSession();
        WebApplication? app = null;
        try
        {
            app = BuildListener(scope, out var token);
            await StartServer(app).ConfigureAwait(false);
            var revoke = scope.Stopped.Register(() => _ = Task.Run(() => StopRevokedSessionAsync(scope)));
            _session = new(app, scope, app.Urls.Single() + "/mcp", token, revoke);
        }
        catch
        {
            scope.Stop();
            try { if (app != null) await app.DisposeAsync().ConfigureAwait(false); }
            finally { scope.Dispose(); }
            throw;
        }
        Changed?.Invoke();
    }

    private WebApplication BuildListener(IAutomationSession scope, out string token)
    {
        token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var expectedAuthorization = Encoding.ASCII.GetBytes("Bearer " + token);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(WebApplication).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IHostLifetime, EmbeddedWebHostLifetime>();
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(3));
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 64 * 1024;
            options.Limits.MaxConcurrentConnections = 8;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(15);
        });
        builder.Services.AddSingleton<IAutomationSession>(scope);
        builder.Services.AddMcpServer(options => options.ServerInfo = new()
            {
                Name = "novalist-manuscript",
                Version = hostVersion
            }).WithHttpTransport().WithTools<ManuscriptMcpTools>().WithTools<PlanningMcpTools>()
            .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (context, ct) =>
            {
                var result = await next(context, ct);
                result.Tools = result.Tools.Where(tool =>
                    tool.Name.StartsWith(PlanningMcpTools.ToolPrefix, StringComparison.Ordinal)
                        ? scope.CanReadPlanning && (scope.CanWritePlanning || tool.Annotations?.ReadOnlyHint == true)
                        : tool.Name switch
                        {
                            ManuscriptMcpTools.ReplaceSceneTextName => scope.WriteEnabled,
                            ManuscriptMcpTools.ProposeSceneEditsName => scope.ProposalsEnabled,
                            _ => true
                        }).ToArray();
                return result;
            }));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (context.Request.Host.Host != "127.0.0.1" || context.Request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!scope.Matches)
            {
                context.Response.StatusCode = StatusCodes.Status410Gone;
                return;
            }
            var authorization = context.Request.Headers.Authorization;
            if (authorization.Count != 1 || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(authorization.ToString()), expectedAuthorization))
            {
                context.Response.Headers.WWWAuthenticate = "Bearer";
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next(context);
        });
        app.MapMcp("/mcp");
        return app;
    }

    public (ManuscriptMcpStatus Status, ManuscriptMcpConnection? Connection) ReadState()
    {
        if (_session is not { } session || !session.Scope.Matches)
            return (new(false), null);
        var scope = session.Scope;
        return (new(true, session.Url, scope.BookName, scope.DraftName, scope.WriteEnabled, scope.PlanningAccess, scope.ProposalsEnabled),
            new(session.Url, session.Token));
    }

    public void SetWriteAccess(string expectedUrl, bool enabled, bool proposalsOnly = false)
    {
        if (_session is not { } session || session.Url != expectedUrl || !session.Scope.Matches)
            throw new InvalidOperationException("The manuscript MCP connection changed. Start sharing the current draft before changing access.");

        if (proposalsOnly) session.Scope.ProposalsEnabled = enabled;
        else session.Scope.WriteEnabled = enabled;
        Changed?.Invoke();
    }

    public void SetPlanningAccess(string expectedUrl, string access)
    {
        if (_session is not { } session || session.Url != expectedUrl || !session.Scope.Matches)
            throw new InvalidOperationException("Start sharing the current draft before changing planning access.");
        if (access is not ("none" or "read" or "write"))
            throw new ArgumentException("Choose none, read, or write for planning access.");

        session.Scope.PlanningAccess = access;
        Changed?.Invoke();
    }

    public async Task DrainRevokedSessionAsync()
    {
        // The cancellation callback clears _session before the listener finishes
        // shutting down. Join that work even if the session is already absent.
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_session is { } session && !session.Scope.Matches)
                await StopSessionAsync().ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task StopRevokedSessionAsync(IAutomationSession scope)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_session?.Scope, scope)) await StopSessionAsync().ConfigureAwait(false);
        }
        catch (Exception error) { Console.Error.WriteLine($"Novalist MCP shutdown: {error.Message}"); }
        finally { _lifecycle.Release(); }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopSessionAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task StopSessionAsync()
    {
        var session = Interlocked.Exchange(ref _session, null);
        if (session == null) return;

        // Cancel tool calls queued at the host before waiting for HTTP requests to finish.
        session.Revoke.Dispose();
        session.Scope.Stop();
        try { await session.App.StopAsync().ConfigureAwait(false); }
        finally
        {
            try { await session.App.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                session.Scope.Dispose();
                Changed?.Invoke();
            }
        }
    }

    private sealed record Session(WebApplication App, IAutomationSession Scope, string Url, string Token,
        CancellationTokenRegistration Revoke);

    public ValueTask DisposeAsync() => new(StopAsync());

    // aislop-ignore-next-line ai-slop/csharp-sync-over-async -- StopAsync finishes the listener before the workspace is disposed.
    public void Dispose() => StopAsync().GetAwaiter().GetResult();
}
