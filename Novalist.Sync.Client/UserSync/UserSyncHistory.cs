namespace Novalist.Sync.Client.UserSync;

public enum UserSyncAction { Unchanged, Upload, Pull, Conflict }

public sealed record UserSyncDecision(UserSyncAction Action, UserSyncRevision? RemoteRevision = null);

public static class UserSyncHistory
{
    public static IReadOnlyList<UserSyncRevision> Heads(IReadOnlyList<UserSyncRevision> revisions)
    {
        var byId = new Dictionary<Guid, UserSyncRevision>();
        foreach (var revision in revisions)
        {
            UserSyncCheckpoint.ValidateRevision(revision);
            if (!byId.TryAdd(revision.Id, revision))
                throw new InvalidDataException("The sync folder contains duplicate revision IDs.");
        }

        var edges = revisions.SelectMany(revision => revision.Parents().Select(parent => (Parent: parent, Child: revision.Id))).ToArray();
        foreach (var edge in edges)
            if (!byId.ContainsKey(edge.Parent))
                throw new InvalidDataException("A previous revision has not downloaded yet. Let the storage provider finish syncing and retry.");

        var childrenByParent = edges.ToLookup(edge => edge.Parent, edge => edge.Child);
        var parentCounts = revisions.ToDictionary(revision => revision.Id, revision => revision.Parents().Count());
        var pending = new Queue<Guid>(parentCounts.Where(entry => entry.Value == 0).Select(entry => entry.Key));
        var visited = 0;
        var heads = new List<UserSyncRevision>();
        while (pending.TryDequeue(out var id))
        {
            visited++;
            if (!childrenByParent.Contains(id)) heads.Add(byId[id]);
            foreach (var child in childrenByParent[id])
                if (--parentCounts[child] == 0) pending.Enqueue(child);
        }
        if (visited != byId.Count) throw new InvalidDataException("The sync history contains a cycle.");
        return heads.OrderBy(revision => revision.Id).ToArray();
    }

    /// <summary>Plan a sync against the revision last applied to this device.</summary>
    public static UserSyncDecision Decide(IReadOnlyList<UserSyncRevision> revisions, Guid? baselineId, string? localContentHash)
    {
        var heads = Heads(revisions);
        var baseline = baselineId is Guid id ? revisions.FirstOrDefault(revision => revision.Id == id) : null;
        if (baselineId.HasValue && baseline is null)
            throw new InvalidDataException("The device's last synced revision is missing. Check the selected folder and let it finish syncing.");
        if (heads.Count > 1) return new(UserSyncAction.Conflict);
        if (heads.Count == 0) return new(localContentHash is null ? UserSyncAction.Unchanged : UserSyncAction.Upload);

        var head = heads[0];
        if (localContentHash is null) return new(UserSyncAction.Pull, head);
        if (SameHash(localContentHash, head.ContentHash)) return new(UserSyncAction.Unchanged, head);
        if (baseline is null) return new(UserSyncAction.Conflict, head);
        if (baseline.Id == head.Id) return new(UserSyncAction.Upload, head);
        if (SameHash(localContentHash, baseline.ContentHash)) return new(UserSyncAction.Pull, head);
        return new(UserSyncAction.Conflict, head);
    }

    private static bool SameHash(string first, string second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
