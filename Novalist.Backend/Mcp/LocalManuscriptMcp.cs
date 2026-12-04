#if NOVALIST_IMPORT_API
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
#endif

namespace Novalist.Backend.Mcp;

internal sealed record ManuscriptMcpStatus(bool Running, string? Url = null, string? Book = null, string? Draft = null, bool WriteEnabled = false);
internal sealed record ManuscriptMcpConnection(string Url, string Token);

internal sealed class LocalManuscriptMcp : IDisposable, IAsyncDisposable
{
#if NOVALIST_IMPORT_API
    private readonly Workspace _workspace;
    private readonly SemaphoreSlim _workspaceGate;
    private Session? _session;
    internal Func<WebApplication, Task> StartServer { get; set; } = static app => app.StartAsync();
#endif

    public LocalManuscriptMcp(Workspace workspace, SemaphoreSlim workspaceGate)
    {
#if NOVALIST_IMPORT_API
        _workspace = workspace;
        _workspaceGate = workspaceGate;
#endif
    }

#if NOVALIST_IMPORT_API
    // Start, stop and scope checks from the desktop RPCs run under the workspace gate.
    public async Task<ManuscriptMcpStatus> StartAsync()
    {
        await StopIfScopeChangedAsync().ConfigureAwait(false);
        if (_session != null) return Status();

        var scope = new ManuscriptMcpScope(_workspace, _workspaceGate);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var expectedAuthorization = Encoding.ASCII.GetBytes("Bearer " + token);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(LocalManuscriptMcp).Assembly.GetName().Name,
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
        builder.Services.AddSingleton(scope);
        builder.Services.AddMcpServer(options => options.ServerInfo = new()
            {
                Name = "novalist-manuscript",
                Version = Novalist.Core.VersionInfo.Version
            }).WithHttpTransport().WithTools<ManuscriptMcpTools>()
            .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (context, ct) =>
            {
                var result = await next(context, ct);
                if (!scope.WriteEnabled)
                    result.Tools = result.Tools.Where(tool => tool.Name != ManuscriptMcpTools.ReplaceSceneTextName).ToArray();
                return result;
            }));

        var app = builder.Build();
        try
        {
            app.Use(async (context, next) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (context.Request.Host.Host != "127.0.0.1" || context.Request.Headers.ContainsKey("Origin"))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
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
            await StartServer(app).ConfigureAwait(false);
            _session = new(app, scope, app.Urls.Single() + "/mcp", token);
            _workspace.UiBridge.ManuscriptMcpStatusChanged();
            return Status();
        }
        catch
        {
            scope.Stop();
            try { await app.DisposeAsync().ConfigureAwait(false); }
            finally { scope.Dispose(); }
            throw;
        }
    }

    public ManuscriptMcpStatus Status() => _session is { } session && session.Scope.Matches
        ? new(true, session.Url, session.Scope.BookName, session.Scope.DraftName, session.Scope.WriteEnabled)
        : new(false);

    public ManuscriptMcpStatus SetWriteAccess(string expectedUrl, bool enabled)
    {
        if (_session is not { } session || session.Url != expectedUrl || !session.Scope.Matches)
            throw new InvalidOperationException("The manuscript MCP connection changed. Start sharing the current draft before changing access.");

        session.Scope.WriteEnabled = enabled;
        _workspace.UiBridge.ManuscriptMcpStatusChanged();
        return Status();
    }

    public ManuscriptMcpConnection Connection() => _session is { } session && session.Scope.Matches
        ? new(session.Url, session.Token)
        : throw new InvalidOperationException("Start the manuscript MCP server in Novalist first.");

    public Task StopIfScopeChangedAsync()
        => _session is { } session && !session.Scope.Matches ? StopAsync() : Task.CompletedTask;

    public async Task StopAsync()
    {
        var session = Interlocked.Exchange(ref _session, null);
        if (session == null) return;

        // A tool may be waiting for the gate held by this RPC. Cancel its wait before stopping Kestrel.
        session.Scope.Stop();
        try { await session.App.StopAsync().ConfigureAwait(false); }
        finally
        {
            try { await session.App.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                session.Scope.Dispose();
                _workspace.UiBridge.ManuscriptMcpStatusChanged();
            }
        }
    }

    private sealed record Session(WebApplication App, ManuscriptMcpScope Scope, string Url, string Token);
#else
    public Task<ManuscriptMcpStatus> StartAsync() => throw new PlatformNotSupportedException("Manuscript MCP is available on desktop.");
    public ManuscriptMcpStatus Status() => new(false);
    public ManuscriptMcpStatus SetWriteAccess(string expectedUrl, bool enabled) => throw new PlatformNotSupportedException("Manuscript MCP is available on desktop.");
    public ManuscriptMcpConnection Connection() => throw new PlatformNotSupportedException("Manuscript MCP is available on desktop.");
    public Task StopIfScopeChangedAsync() => Task.CompletedTask;
    public Task StopAsync() => Task.CompletedTask;
#endif

    public ValueTask DisposeAsync() => new(StopAsync());

    // aislop-ignore-next-line ai-slop/csharp-sync-over-async -- StopAsync finishes the listener before the workspace is disposed.
    public void Dispose() => StopAsync().GetAwaiter().GetResult();
}
