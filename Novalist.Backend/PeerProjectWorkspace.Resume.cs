#if NOVALIST_COLLABORATION
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Novalist.Sync.Client;

namespace Novalist.Backend;

internal sealed partial class PeerProjectWorkspace
{
    private sealed record SavedConnection(string ProjectIdentity, string Link, string? Name = null, DateTimeOffset LastUsed = default, string? Root = null);

    internal async Task<SavedHostedProjectDto?> SavedAsync()
    {
        if (workspace.Projects.ProjectRoot is not { } root) return null;
        var saved = await SavedConnectionAsync(root, CancellationToken.None);
        if (saved is null) return null;
        var invitation = RelayPeerInvitation.Parse(saved.Link);
        return new(invitation.Server.AbsoluteUri, invitation.Invitation.Address.ProjectId, null, LastUsed: saved.LastUsed);
    }

    internal async Task<HostedSessionDto> ResumeAsync(CancellationToken ct, string? name = null)
    {
        workspace.RequireNoSharedSession();
        var root = workspace.Projects.ProjectRoot ?? throw new InvalidOperationException("Open a local project first.");
        var saved = await SavedConnectionAsync(root, ct)
            ?? throw new InvalidOperationException("This copy has no live host connection. Ask the host to start a session and send a new invitation.");
        var invitation = RelayPeerInvitation.Parse(saved.Link);
        return await JoinAsync(invitation.Server, saved.Link, root, ct, name ?? saved.Name);
    }

    private async Task RememberAsync(RelayPeerInvitation invitation, string root, string name, CancellationToken ct)
    {
        var projectId = await ProjectIdentityAsync(root);
        var payload = JsonSerializer.Serialize(new SavedConnection(projectId, invitation.ToLink(), name, DateTimeOffset.UtcNow, root));
        await credentials.WriteAsync(ConnectionKey(root), payload, ct);
        await credentials.WriteAsync(ProjectConnectionKey(projectId), payload, ct);
    }

    private async Task<SavedConnection?> SavedConnectionAsync(string root, CancellationToken ct)
    {
        var projectId = await ProjectIdentityAsync(root);
        var json = await credentials.ReadAsync(ConnectionKey(root), ct);
        if (json is not null)
        {
            var saved = JsonSerializer.Deserialize<SavedConnection>(json)
                ?? throw new InvalidDataException("The saved live host connection is incomplete.");
            if (saved.ProjectIdentity != projectId)
                throw new InvalidDataException("The saved connection belongs to a different local project.");
            return saved;
        }
        var relocatedJson = await credentials.ReadAsync(ProjectConnectionKey(projectId), ct);
        if (relocatedJson is null) return null;
        var relocated = JsonSerializer.Deserialize<SavedConnection>(relocatedJson);
        if (relocated is null || relocated.ProjectIdentity != projectId
            || (!string.IsNullOrEmpty(relocated.Root) && await workspace.FileService.DirectoryExistsAsync(relocated.Root)))
            return null;
        var migrated = relocated with { Root = root };
        var migratedJson = JsonSerializer.Serialize(migrated);
        await credentials.WriteAsync(ConnectionKey(root), migratedJson, ct);
        await credentials.WriteAsync(ProjectConnectionKey(projectId), migratedJson, ct);
        if (!string.IsNullOrEmpty(relocated.Root))
            await credentials.RemoveAsync(ConnectionKey(relocated.Root), ct);
        return migrated;
    }

    private async Task<string> ProjectIdentityAsync(string root)
    {
        using var metadata = JsonDocument.Parse(await workspace.FileService.ReadBytesAsync(SharedProjectPath.Resolve(root, ".novalist/project.json")));
        return metadata.RootElement.GetProperty("id").GetString() ?? throw new InvalidDataException("The project identity is missing.");
    }

    private static string ConnectionKey(string root)
    {
        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (OperatingSystem.IsWindows()) canonical = canonical.ToUpperInvariant();
        return "relay-session:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string ProjectConnectionKey(string projectId) =>
        "relay-session-id:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(projectId)));
}
#endif
