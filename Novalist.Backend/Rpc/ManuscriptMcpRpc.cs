using Novalist.Backend.Mcp;
using StreamJsonRpc;

namespace Novalist.Backend.Rpc;

internal sealed class ManuscriptMcpRpc(LocalManuscriptMcp server, Workspace workspace)
{
    [JsonRpcMethod("manuscriptMcp/start")]
    public Task<ManuscriptMcpStatus> Start(string projectPath, string bookId, string draftId)
    {
        var projects = workspace.Projects;
        if (projects.ProjectRoot != projectPath || projects.ActiveBook?.Id != bookId
            || projects.ActiveBook?.ActiveDraftId != draftId)
            throw new InvalidOperationException("The open draft changed. Start the MCP server again for the current draft.");
        return server.StartAsync();
    }

    [JsonRpcMethod("manuscriptMcp/status")]
    public ManuscriptMcpStatus Status() => server.Status();

    [JsonRpcMethod("manuscriptMcp/setWriteAccess")]
    public ManuscriptMcpStatus SetWriteAccess(string expectedUrl, bool enabled)
        => server.SetWriteAccess(expectedUrl, enabled);

    [JsonRpcMethod("manuscriptMcp/connection")]
    public ManuscriptMcpConnection Connection() => server.Connection();

    [JsonRpcMethod("manuscriptMcp/stop")]
    public async Task<ManuscriptMcpStatus> Stop()
    {
        await server.StopAsync();
        return server.Status();
    }
}
