using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Foundation;
using Microsoft.Maui.ApplicationModel;
using Novalist.Sync.Client;

namespace Novalist.Mobile.Services;

internal static partial class ICloudDriveFolder
{
    private const string Extension = ".nvsync";
    private const string StagingPrefix = ".novalist-icloud-";
    private const string StagingExtension = ".stage";
    private const uint RenameExclusive = 0x00000004;
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(20);

    [DllImport("libSystem.dylib", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int Rename(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination,
        uint flags);

    internal static async Task<string[]> ListAsync(string accountId, string? projectFolder, CancellationToken ct)
    {
        if (projectFolder is not null) ValidateProject(projectFolder);
        var folder = await ResolveAsync(ct, accountId).ConfigureAwait(false);
        var names = await MainThread.InvokeOnMainThreadAsync(() =>
            QueryDocumentsAsync(folder.Path, projectFolder, ct)).ConfigureAwait(false);
        await VerifyAccountAsync(accountId, ct).ConfigureAwait(false);
        return names;
    }

    internal static async Task<bool> PrepareReadAsync(string accountId, string projectFolder, string revisionName, CancellationToken ct)
    {
        var revision = await RevisionPathAsync(accountId, projectFolder, revisionName, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            using var url = NSUrl.FromFilename(revision);
            if (url.TryGetResource(NSUrl.UbiquitousItemDownloadingStatusKey, out var status) &&
                status?.Equals(NSUrl.UbiquitousItemDownloadingStatusCurrent) == true && File.Exists(revision))
                return true;

            // A newly created local revision may not have iCloud metadata yet.
            if (status is null && File.Exists(revision))
                return true;
            if (!NSFileManager.DefaultManager.StartDownloadingUbiquitous(url, out var error))
                throw new IOException($"iCloud Drive could not download a project revision ({error?.Domain}, {error?.Code}).");
            return false;
        }, ct).ConfigureAwait(false);
    }

    internal static async Task CommitAsync(string accountId, string projectFolder, string revisionName, string stagedPath, CancellationToken ct)
    {
        var revision = await RevisionPathAsync(accountId, projectFolder, revisionName, ct).ConfigureAwait(false);
        var source = PrivateStagingPath(stagedPath);
        var coordinator = new IosFileAccessCoordinator();
        await coordinator.WriteAsync(revision, false, candidate =>
        {
            if (!string.Equals(candidate, revision, StringComparison.Ordinal))
                throw new IOException("iCloud Drive moved the project folder during sync. Retry before saving a revision.");
            var temporary = revision + "." + Guid.NewGuid().ToString("N") + ".stage";
            try
            {
                using (var input = File.OpenRead(source))
                using (var output = new FileStream(temporary, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                }))
                {
                    input.CopyTo(output);
                    output.Flush(flushToDisk: true);
                }
                ct.ThrowIfCancellationRequested();
                RequireSameAccount(accountId);
                if (Rename(temporary, revision, RenameExclusive) != 0)
                    throw new IOException("iCloud Drive could not save a new project revision.",
                        new Win32Exception(Marshal.GetLastPInvokeError()));
                return true;
            }
            finally { File.Delete(temporary); }
        }).ConfigureAwait(false);
    }

    private static async Task<string[]> QueryDocumentsAsync(string root, string? projectFolder, CancellationToken ct)
    {
        using var revisionPattern = new NSString("*" + Extension);
        using var query = new NSMetadataQuery
        {
            SearchScopes = [NSMetadataQuery.UbiquitousDocumentsScope],
            Predicate = NSPredicate.FromFormat("%K LIKE %@", NSMetadataQuery.ItemFSNameKey, revisionPattern)
        };
        var completion = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifications = NSNotificationCenter.DefaultCenter;
        using var observer = notifications.AddObserver(NSMetadataQuery.DidFinishGatheringNotification, _ =>
        {
            try
            {
                query.DisableUpdates();
                completion.TrySetResult(CollectLeaves(query.Results, root, projectFolder));
            }
            catch (Exception error) { completion.TrySetException(error); }
        }, query);
        try
        {
            if (!query.StartQuery()) throw new IOException("iCloud Drive could not start discovering project revisions.");
            return await completion.Task.WaitAsync(MetadataTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException error)
        {
            throw new IOException("iCloud Drive is still discovering project revisions. Retry in a moment.", error);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                query.StopQuery();
                notifications.RemoveObserver(observer);
            }).ConfigureAwait(false);
        }
    }

    private static string[] CollectLeaves(NSMetadataItem[] items, string root, string? projectFolder)
    {
        var results = new HashSet<string>(StringComparer.Ordinal);
        root = NormalizePath(root);
        foreach (var item in items)
        {
            if (item.ValueForAttribute(NSMetadataQuery.ItemURLKey.ToString()) is not NSUrl { Path: { } itemPath })
                continue;
            var relative = Path.GetRelativePath(root, NormalizePath(itemPath));
            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts is not [var project, var revision] || !ProjectName().IsMatch(project) || !RevisionName().IsMatch(revision))
                continue;
            if (projectFolder is null) results.Add(project);
            else if (project == projectFolder) results.Add(revision);
        }
        return results.Order(StringComparer.Ordinal).ToArray();
    }

    private static string NormalizePath(string path)
    {
        using var text = new NSString(path);
        using var normalized = text.ResolveSymlinksInPath();
        return normalized.ToString();
    }

    private static async Task<string> RevisionPathAsync(string accountId, string project, string revision, CancellationToken ct)
    {
        ValidateProject(project);
        if (!RevisionName().IsMatch(revision)) throw new InvalidDataException("The iCloud revision name is invalid.");
        var folder = await ResolveAsync(ct, accountId).ConfigureAwait(false);
        return SharedProjectPath.Resolve(folder.Path, project + "/" + revision);
    }

    private static void ValidateProject(string project)
    {
        if (project.Length > 255 || !ProjectName().IsMatch(project))
            throw new InvalidDataException("The iCloud project folder name is invalid.");
        SharedProjectPath.Validate(project);
    }

    private static string PrivateStagingPath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException("The iCloud staging file is invalid.");
        var name = Path.GetFileName(path);
        var directory = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var fullPath = Path.Combine(directory, name);
        if (path != fullPath || !name.StartsWith(StagingPrefix, StringComparison.Ordinal) ||
            !name.EndsWith(StagingExtension, StringComparison.Ordinal) ||
            name.Length != StagingPrefix.Length + 32 + StagingExtension.Length ||
            !Guid.TryParseExact(name.AsSpan(StagingPrefix.Length, 32), "N", out var id) ||
            !name.AsSpan(StagingPrefix.Length, 32).SequenceEqual(id.ToString("N")) ||
            !File.Exists(fullPath) || new FileInfo(fullPath).LinkTarget is not null ||
            (File.GetUnixFileMode(fullPath) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            throw new InvalidDataException("The iCloud staging file is invalid.");
        using var url = NSUrl.FromFilename(fullPath);
        if (!url.TryGetResource(NSUrl.IsRegularFileKey, out var regular) || regular is not NSNumber { BoolValue: true })
            throw new InvalidDataException("The iCloud staging file must be a regular file.");
        return fullPath;
    }

    private static Task VerifyAccountAsync(string accountId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return MainThread.InvokeOnMainThreadAsync(() => RequireSameAccount(accountId));
    }

    private static void RequireSameAccount(string accountId)
    {
        using var identity = GetIdentity();
        using var archive = NSKeyedArchiver.GetArchivedData(identity, requiresSecureCoding: false, out _)
            ?? throw new IOException("Novalist could not verify the iCloud account on this device.");
        var bytes = archive.ToArray();
        try
        {
            if (accountId != Convert.ToHexStringLower(SHA256.HashData(bytes)))
                throw new InvalidOperationException("Sign in to the Apple Account used to set up this sync.");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    [GeneratedRegex(@"^(?<name>[^/\\]+) \([0-9a-f]{8} Novalist Sync\)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectName();

    [GeneratedRegex(@"^[0-9a-f]{32}\.nvsync\z", RegexOptions.CultureInvariant)]
    private static partial Regex RevisionName();
}
