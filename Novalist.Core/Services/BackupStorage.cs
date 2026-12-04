using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Novalist.Core.Services;

/// <summary>
/// Assigns backup directories to project locations. Existing unmarked archives
/// have no reliable owner and are left available for explicit recovery only.
/// </summary>
// aislop-ignore-next-line complexity/function-too-long -- Primary-constructor class declaration; the scanner counts independent methods as one constructor body.
internal sealed class BackupStorage(IFileService files)
{
    internal const string OwnerFileName = ".novalist-backup-owner";
    internal const string ProjectIdFileName = ".novalist-backup-project-id";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<string> ResolveAsync(string projectRoot, string preferredFolder)
    {
        if (IsWithinProject(projectRoot, preferredFolder))
            throw new InvalidOperationException("Choose a backup folder outside the project folder.");

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        var owner = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner))).ToLowerInvariant();
        var projectId = await ReadProjectIdAsync(root).ConfigureAwait(false);

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var subdirectories = (await files.GetDirectoriesAsync(preferredFolder).ConfigureAwait(false))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToList();
            var candidates = new List<string> { preferredFolder };
            candidates.AddRange(subdirectories.Where(path => files.GetFileName(path) == name ||
                files.GetFileName(path).StartsWith(name + "-", StringComparison.Ordinal)));

            // Search existing ownership first: removing old unowned ZIPs must
            // never switch a project away from its established history.
            foreach (var candidate in candidates)
                if (await IsOwnedAsync(candidate, owner).ConfigureAwait(false))
                    return candidate;

            // On iOS an app update relocates the container UUID, changing the
            // absolute path of app-owned projects while preserving project.json's ID.
            // Adopt a backup folder by ID only when its previous path is gone so two
            // live copies with the same ID still keep separate backup histories.
            if (projectId != null)
            {
                foreach (var candidate in subdirectories.Prepend(preferredFolder))
                {
                    if (await TryAdoptRelocatedAsync(candidate, owner, projectId).ConfigureAwait(false))
                        return candidate;
                }
            }

            if (await TryClaimAsync(preferredFolder, owner, projectId).ConfigureAwait(false))
                return preferredFolder;

            for (var suffix = 1; ; suffix++)
            {
                var folderName = suffix == 1 ? name : name + "-" + suffix.ToString(CultureInfo.InvariantCulture);
                var candidate = files.CombinePath(preferredFolder, folderName);
                if (await TryClaimAsync(candidate, owner, projectId).ConfigureAwait(false))
                    return candidate;
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<string?> ReadProjectIdAsync(string projectRoot)
    {
        var manifest = files.CombinePath(projectRoot, ".novalist", "project.json");
        if (files.UsesPhysicalPaths)
        {
            if (new DirectoryInfo(projectRoot).LinkTarget is not null)
                throw new IOException("Cannot back up linked project folders.");
            WritingOperationJournal.RequirePhysicalPath(projectRoot, manifest);
        }
        if (!await files.ExistsAsync(manifest).ConfigureAwait(false))
            return null;
        try
        {
            using var document = JsonDocument.Parse(await files.ReadTextAsync(manifest).ConfigureAwait(false));
            return document.RootElement.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(id.GetString())
                ? id.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<bool> IsOwnedAsync(string folder, string owner)
    {
        var marker = files.CombinePath(folder, OwnerFileName);
        return await files.ExistsAsync(marker).ConfigureAwait(false) &&
            string.Equals(await files.ReadTextAsync(marker).ConfigureAwait(false), owner, StringComparison.Ordinal);
    }

    private async Task<bool> TryAdoptRelocatedAsync(string folder, string owner, string projectId)
    {
        var idMarker = files.CombinePath(folder, ProjectIdFileName);
        if (!await files.ExistsAsync(idMarker).ConfigureAwait(false) ||
            !string.Equals(await files.ReadTextAsync(idMarker).ConfigureAwait(false), projectId, StringComparison.Ordinal))
            return false;

        var ownerMarker = files.CombinePath(folder, OwnerFileName);
        if (!await files.ExistsAsync(ownerMarker).ConfigureAwait(false))
            return false;

        var recordedOwner = await files.ReadTextAsync(ownerMarker).ConfigureAwait(false);
        if (await files.DirectoryExistsAsync(recordedOwner).ConfigureAwait(false))
            return false;

        await files.WriteTextAsync(ownerMarker, owner).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> TryClaimAsync(string folder, string owner, string? projectId)
    {
        if (await IsOwnedAsync(folder, owner).ConfigureAwait(false))
            return true;
        // Even an empty preexisting directory has no proven owner. Reserve a
        // new directory atomically rather than inspecting and then claiming an
        // existing one while an older app could still be writing archives.
        if (await files.DirectoryExistsAsync(folder).ConfigureAwait(false))
            return false;

        var temporary = files.CombinePath(files.GetDirectoryName(folder), ".novalist-backup-claim-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Publish a complete directory and marker in one no-overwrite
            // rename. A competing process either sees our complete ownership
            // record or wins the reservation itself.
            await files.CreateDirectoryAsync(temporary).ConfigureAwait(false);
            await files.WriteTextAsync(files.CombinePath(temporary, OwnerFileName), owner).ConfigureAwait(false);
            if (projectId != null)
                await files.WriteTextAsync(files.CombinePath(temporary, ProjectIdFileName), projectId).ConfigureAwait(false);
            try
            {
                await files.MoveDirectoryAsync(temporary, folder).ConfigureAwait(false);
            }
            catch (IOException)
            {
                if (!await files.DirectoryExistsAsync(folder).ConfigureAwait(false))
                    throw;
                return await IsOwnedAsync(folder, owner).ConfigureAwait(false);
            }
        }
        finally
        {
            await files.DeleteDirectoryAsync(temporary).ConfigureAwait(false);
        }
        return true;
    }

    internal static bool IsWithinProject(string projectRoot, string candidate)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(projectRoot), Path.GetFullPath(candidate));
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }
}
