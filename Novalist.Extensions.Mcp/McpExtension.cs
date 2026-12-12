using System.Runtime.CompilerServices;
using System.Text.Json;
using Novalist.Sdk;
using Novalist.Sdk.Automation;
using Novalist.Sdk.Hooks;
using Novalist.Sdk.Services;

namespace Novalist.Extensions.Mcp;

public sealed class McpExtension : IExtension, IWebViewContributor
{
    public const string ExtensionId = "com.novalist.fork.mcp";
    public const string ViewKey = ExtensionId + ".connection";

    private ConnectionPanel? _panel;

    public string Id => ExtensionId;
    public string DisplayName => "Novalist MCP";
    public string Description => "Connect a local MCP client to the manuscript and Timeline.";
    public string Version => "0.2.0";
    public string Author => "Novalist Fork";

    public void Initialize(IHostServices host)
    {
        // Check before resolving the new SDK member so older hosts report a load error.
        if (typeof(IHostServices).GetProperty("Automation") == null)
            throw new InvalidOperationException("Install a Novalist build with extension automation support.");
        InitializePanel(host);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InitializePanel(IHostServices host)
    {
        if (typeof(IAutomationSession).GetProperty("ProposalsEnabled") == null)
            throw new InvalidOperationException("Install a Novalist build with manuscript proposal support.");
        var automation = host.Automation
            ?? throw new InvalidOperationException("Extension automation is unavailable in this edition of Novalist.");
        _panel = new ConnectionPanel(new LocalManuscriptMcp(automation, host.HostVersion),
            automation);
    }

    public IWebViewController? CreateController(string viewKey) => viewKey == ViewKey ? _panel : null;

    public void Shutdown()
    {
        var panel = Interlocked.Exchange(ref _panel, null);
        panel?.Dispose();
    }
}

internal sealed class ConnectionPanel : IWebViewController, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly LocalManuscriptMcp _server;
    private readonly IExtensionAutomationService _automation;

    public ConnectionPanel(LocalManuscriptMcp server, IExtensionAutomationService automation)
    {
        _server = server;
        _automation = automation;
        _server.Changed += NotifyPanel;
        _automation.AvailabilityChanged += NotifyPanel;
    }

    public event Action<string>? MessagePosted;

    public async Task<string?> OnMessageAsync(string json)
    {
        PanelRequest? request = null;
        try
        {
            request = JsonSerializer.Deserialize<PanelRequest>(json, JsonOptions);
            switch (request?.Action)
            {
                case "status":
                    break;
                case "start":
                    await _server.StartAsync().ConfigureAwait(false);
                    break;
                case "stop":
                    await _server.StopAsync().ConfigureAwait(false);
                    break;
                case "sceneEdits":
                    _server.SetWriteAccess(request.Url ?? "", request.Enabled);
                    break;
                case "sceneProposals":
                    _server.SetWriteAccess(request.Url ?? "", request.Enabled, proposalsOnly: true);
                    break;
                case "planningAccess":
                    _server.SetPlanningAccess(request.Url ?? "", request.Access ?? "");
                    break;
                default:
                    return null;
            }
            // Draft switches can revoke a session before its listener has shut down.
            await _server.DrainRevokedSessionAsync().ConfigureAwait(false);
            return State(request!.Id);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or JsonException)
        {
            return State(request?.Id, error.Message);
        }
    }

    private string State(int? id, string? error = null)
    {
        var (status, connection) = _server.ReadState();
        return JsonSerializer.Serialize(new
        {
            id, canStart = _automation.CanOpenSession, status, connection, error
        }, JsonOptions);
    }

    private void NotifyPanel() => MessagePosted?.Invoke("""{"changed":true}""");

    public void Dispose()
    {
        _automation.AvailabilityChanged -= NotifyPanel;
        _server.Changed -= NotifyPanel;
        _server.Dispose();
    }

    private sealed record PanelRequest(int Id, string Action, string? Url, bool Enabled, string? Access);
}
