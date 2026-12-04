namespace Novalist.Sync.Client.UserSync;

public sealed record UserSyncRevision(Guid Id, Guid? ParentId, string ContentHash, string ArchiveHash, long Length,
    IReadOnlyList<Guid>? ResolvedParents = null)
{
    internal IEnumerable<Guid> Parents()
    {
        if (ParentId is Guid parent) yield return parent;
        foreach (var resolved in ResolvedParents ?? []) yield return resolved;
    }
}

public interface IUserSyncStore
{
    Task<IReadOnlyList<UserSyncRevision>> ListAsync(CancellationToken ct);
    Task<Stream> OpenAsync(Guid id, CancellationToken ct);
    Task PublishAsync(UserSyncRevision revision, Stream checkpoint, CancellationToken ct);
}

/// <summary>File operations used to store immutable revisions in a user-selected folder.</summary>
public interface IUserSyncFolder
{
    Task<IReadOnlyList<string>> GetFilesAsync(string directory, CancellationToken ct);
    Task<Stream> OpenReadAsync(string path, CancellationToken ct);
    Task StageAsync(string path, Func<Stream, CancellationToken, Task> write, CancellationToken ct);
    Task MoveAsync(string source, string destination, CancellationToken ct);
    Task DeleteAsync(string path, CancellationToken ct);
}
