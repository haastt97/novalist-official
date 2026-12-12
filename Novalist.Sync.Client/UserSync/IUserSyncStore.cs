namespace Novalist.Sync.Client.UserSync;

public sealed record UserSyncRevision(Guid Id, Guid? ParentId, string ContentHash, string ArchiveHash, long Length,
    IReadOnlyList<Guid>? ResolvedParents = null)
{
    // Optional for older revisions. A random per-project link identifier
    // distinguishes publishing devices without sharing a host or account name.
    public Guid? SourceDevice { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }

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

public readonly record struct UserSyncFileStamp(long Length, DateTime LastWriteTimeUtc)
{
    internal string? FileId { get; init; }
    internal string? Version { get; init; }
}

/// <summary>File operations used to store immutable revisions in a user-selected folder.</summary>
public interface IUserSyncFolder
{
    Task<IReadOnlyList<string>> GetFilesAsync(string directory, CancellationToken ct);
    /// <summary>Returns a stable size and modification time when the provider exposes both.</summary>
    Task<UserSyncFileStamp?> GetFileStampAsync(string path, CancellationToken ct) => Task.FromResult<UserSyncFileStamp?>(null);
    Task<Stream> OpenReadAsync(string path, CancellationToken ct);
    Task StageAsync(string path, Func<Stream, CancellationToken, Task> write, CancellationToken ct);
    Task MoveAsync(string source, string destination, CancellationToken ct);
    Task DeleteAsync(string path, CancellationToken ct);
}
