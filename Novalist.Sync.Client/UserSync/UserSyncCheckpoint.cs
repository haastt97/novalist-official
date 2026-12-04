using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Novalist.Sync.Client.UserSync;

public static class UserSyncCheckpoint
{
    public const long MaxArchiveBytes = 16L * 1024 * 1024 * 1024;

    /// <summary>Fingerprint project data without depending on ZIP entry timestamps or compression.</summary>
    public static async Task<string> GetContentHashAsync(Stream checkpoint, CancellationToken ct)
    {
        var position = checkpoint.Position;
        try
        {
            checkpoint.Position = 0;
            using var archive = new ZipArchive(checkpoint, ZipArchiveMode.Read, leaveOpen: true);
            var manifest = await ProjectCheckpoint.ReadManifestAsync(archive, MaxArchiveBytes, ct);
            var files = new List<CheckpointFile>();
            foreach (var file in manifest.Files.OrderBy(file => file.Path, StringComparer.Ordinal))
            {
                if (file.Path != ".novalist/settings.json") files.Add(file with { Sha256 = file.Sha256.ToUpperInvariant() });
                else if (await NormalizeSettingsAsync(archive, file, ct) is { } settings) files.Add(settings);
            }
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(files)));
        }
        finally { checkpoint.Position = position; }
    }

    public static async Task<UserSyncRevision> DescribeAsync(Stream checkpoint, Guid? parentId, CancellationToken ct)
    {
        var contentHash = await GetContentHashAsync(checkpoint, ct);
        var archiveHash = await GetArchiveHashAsync(checkpoint, ct);
        var revision = new UserSyncRevision(Guid.NewGuid(), parentId, contentHash, archiveHash, checkpoint.Length);
        ValidateRevision(revision);
        return revision;
    }

    public static async Task VerifyAsync(UserSyncRevision revision, Stream checkpoint, CancellationToken ct)
    {
        ValidateRevision(revision);
        if (checkpoint.Length != revision.Length ||
            !SameHash(await GetArchiveHashAsync(checkpoint, ct), revision.ArchiveHash))
            throw new InvalidDataException("The revision's project data is incomplete or changed. Let the storage provider finish syncing and retry.");
        await VerifyContentAsync(revision, checkpoint, ct);
    }

    public static void ValidateRevision(UserSyncRevision revision)
    {
        if (revision.Id == Guid.Empty || revision.ParentId == Guid.Empty || revision.Id == revision.ParentId ||
            revision.Length <= 0 || revision.Length > MaxArchiveBytes ||
            !IsHash(revision.ContentHash) || !IsHash(revision.ArchiveHash))
            throw new InvalidDataException("The project sync revision has invalid metadata.");
        if (revision.ResolvedParents is { Count: > 0 } parents &&
            (revision.ParentId is null || parents.Count > 256 ||
                parents.Any(parent => parent == Guid.Empty || parent == revision.Id || parent == revision.ParentId) ||
                parents.Distinct().Count() != parents.Count))
            throw new InvalidDataException("The project sync revision has invalid conflict resolution parents.");
    }

    internal static async Task VerifyContentAsync(UserSyncRevision revision, Stream checkpoint, CancellationToken ct)
    {
        if (!SameHash(await GetContentHashAsync(checkpoint, ct), revision.ContentHash))
            throw new InvalidDataException("The revision's project contents do not match its fingerprint.");
    }

    private static async Task<string> GetArchiveHashAsync(Stream checkpoint, CancellationToken ct)
    {
        if (checkpoint.Length <= 0 || checkpoint.Length > MaxArchiveBytes)
            throw new InvalidDataException("The project sync archive is empty or exceeds the 16 GiB limit.");
        var position = checkpoint.Position;
        try
        {
            checkpoint.Position = 0;
            return Convert.ToHexString(await SHA256.HashDataAsync(checkpoint, ct));
        }
        finally { checkpoint.Position = position; }
    }

    private static async Task<CheckpointFile?> NormalizeSettingsAsync(ZipArchive archive, CheckpointFile file, CancellationToken ct)
    {
        var entry = archive.GetEntry("files/" + file.Path) ?? throw new InvalidDataException("Missing project settings in sync archive.");
        if (entry.Length != file.Length || entry.Length > 64 * 1024 * 1024)
            throw new InvalidDataException("Invalid project settings size in sync archive.");
        await using var stream = entry.Open();
        var settings = await JsonNode.ParseAsync(stream, cancellationToken: ct) as JsonObject
            ?? throw new InvalidDataException("Invalid project settings in sync archive.");
        // Retaining local preferences during installation can add empty shared sections.
        foreach (var section in new[] { "overrides", "wordCountGoals" })
            if (settings[section] is JsonObject { Count: 0 }) settings.Remove(section);
        if (settings.Count == 0) return null;
        var canonical = JsonSerializer.SerializeToUtf8Bytes(settings);
        return file with { Length = canonical.Length, Sha256 = Convert.ToHexString(SHA256.HashData(canonical)) };
    }

    internal static bool SameHash(string first, string second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
}
