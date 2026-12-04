using Novalist.Core.Services;

namespace Novalist.Mobile.Services;

/// <summary>
/// Archive operations routed through <see cref="CoordinatedFileService"/> so
/// iOS file-provider and iCloud Drive projects download before archiving and
/// notify the provider on backup writes and restores.
/// </summary>
public sealed class CoordinatedArchiveService(IFileService files, string cacheDirectory) : ICancellableArchiveService
{
    private readonly ArchiveService _local = new();

    public Task<int> CreateFromDirectoryAsync(
        string sourceDirectory,
        string destinationZipPath,
        IReadOnlyCollection<string> excludedDirectoryNames)
        => CreateFromDirectoryAsync(sourceDirectory, destinationZipPath, excludedDirectoryNames, CancellationToken.None);

    public async Task<int> CreateFromDirectoryAsync(
        string sourceDirectory,
        string destinationZipPath,
        IReadOnlyCollection<string> excludedDirectoryNames,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (await files.ExistsAsync(destinationZipPath).ConfigureAwait(false)
            || await files.DirectoryExistsAsync(destinationZipPath).ConfigureAwait(false))
            throw new IOException("The backup destination already exists.");

        var staging = NewStagingDirectory();
        try
        {
            var stagedSource = Path.Combine(staging, "project");
            await CopyAsync(files, sourceDirectory, new FileService(), stagedSource, excludedDirectoryNames, cancellationToken)
                .ConfigureAwait(false);
            var stagedArchive = Path.Combine(staging, "backup.zip");
            cancellationToken.ThrowIfCancellationRequested();
            var count = await _local.CreateFromDirectoryAsync(stagedSource, stagedArchive, excludedDirectoryNames)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await PublishArchiveAsync(stagedArchive, destinationZipPath).ConfigureAwait(false);
            return count;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    public async Task<int> ExtractToDirectoryAsync(string zipPath, string destinationDirectory)
    {
        var staging = NewStagingDirectory();
        try
        {
            var archive = await StageArchiveAsync(zipPath, staging).ConfigureAwait(false);
            var extracted = Path.Combine(staging, "extracted");
            var count = await _local.ExtractToDirectoryAsync(archive, extracted).ConfigureAwait(false);
            await CopyAsync(new FileService(), extracted, files, destinationDirectory, []).ConfigureAwait(false);
            return count;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    public async Task RestoreProjectAsync(string zipPath, string destinationDirectory, bool replaceExisting)
    {
        if (!replaceExisting && (await files.DirectoryExistsAsync(destinationDirectory).ConfigureAwait(false)
            || await files.ExistsAsync(destinationDirectory).ConfigureAwait(false)))
            throw new IOException("Choose a new project folder. The destination already exists.");

        var staging = NewStagingDirectory();
        try
        {
            var archive = await StageArchiveAsync(zipPath, staging).ConfigureAwait(false);
            var validated = Path.Combine(staging, "validated");
            await _local.RestoreProjectAsync(archive, validated, replaceExisting: false).ConfigureAwait(false);
            if (replaceExisting)
            {
                await CopyAsync(new FileService(), validated, files, destinationDirectory, [".git"]).ConfigureAwait(false);
                await RemoveObsoleteAsync(destinationDirectory, validated).ConfigureAwait(false);
            }
            else
            {
                await PublishNewAsync(validated, destinationDirectory).ConfigureAwait(false);
            }
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private async Task PublishNewAsync(string source, string destination)
    {
        var temporary = Path.Combine(
            Path.GetDirectoryName(destination) ?? throw new IOException("A project needs a parent folder."),
            ".novalist-restore-" + Guid.NewGuid().ToString("N"));
        try
        {
            await CopyAsync(new FileService(), source, files, temporary, []).ConfigureAwait(false);
            await files.MoveDirectoryAsync(temporary, destination).ConfigureAwait(false);
        }
        finally
        {
            await files.DeleteDirectoryAsync(temporary).ConfigureAwait(false);
        }
    }

    private async Task PublishArchiveAsync(string source, string destination)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await files.WriteBytesAsync(temporary, await File.ReadAllBytesAsync(source).ConfigureAwait(false))
                .ConfigureAwait(false);
            await files.MoveFileAsync(temporary, destination).ConfigureAwait(false);
        }
        finally
        {
            await files.DeleteFileAsync(temporary).ConfigureAwait(false);
        }
    }

    private async Task RemoveObsoleteAsync(string destination, string restored)
    {
        foreach (var file in await files.GetFilesAsync(destination).ConfigureAwait(false))
        {
            if (Path.GetDirectoryName(file) != destination) continue;
            if (!File.Exists(Path.Combine(restored, Path.GetFileName(file))))
                await files.DeleteFileAsync(file).ConfigureAwait(false);
        }
        foreach (var directory in await files.GetDirectoriesAsync(destination).ConfigureAwait(false))
        {
            if (Path.GetFileName(directory).Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
            await RemoveObsoleteAsync(directory, Path.Combine(restored, Path.GetFileName(directory))).ConfigureAwait(false);
            if ((await files.GetFilesAsync(directory).ConfigureAwait(false)).Count == 0
                && (await files.GetDirectoriesAsync(directory).ConfigureAwait(false)).Count == 0)
                await files.DeleteDirectoryAsync(directory, recursive: false).ConfigureAwait(false);
        }
    }

    private async Task<string> StageArchiveAsync(string path, string staging)
    {
        var archive = Path.Combine(staging, "input.zip");
        await File.WriteAllBytesAsync(archive, await files.ReadBytesAsync(path).ConfigureAwait(false))
            .ConfigureAwait(false);
        return archive;
    }

    private string NewStagingDirectory()
    {
        var path = Path.Combine(cacheDirectory, "ios-archive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static Task CopyAsync(IFileService sourceFiles, string sourceRoot, IFileService targetFiles,
        string destinationRoot, IReadOnlyCollection<string> excluded, CancellationToken cancellationToken = default)
    {
        return CopyDirectoryAsync(sourceRoot, destinationRoot);

        async Task CopyDirectoryAsync(string source, string destination)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await sourceFiles.DirectoryExistsAsync(source).ConfigureAwait(false))
                throw new DirectoryNotFoundException("The source folder is unavailable.");
            await targetFiles.CreateDirectoryAsync(destination).ConfigureAwait(false);
            foreach (var file in await sourceFiles.GetFilesAsync(source).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Path.GetDirectoryName(file) != source) continue;
                var name = Path.GetFileName(file);
                if (name.StartsWith(".novalist-save-", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                var bytes = await sourceFiles.ReadBytesAsync(file).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await targetFiles.WriteBytesAsync(Path.Combine(destination, name), bytes).ConfigureAwait(false);
            }
            foreach (var directory in await sourceFiles.GetDirectoriesAsync(source).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(directory);
                if (ArchiveService.IsExcludedDirectory(sourceRoot, directory, excluded)) continue;
                await CopyDirectoryAsync(directory, Path.Combine(destination, name))
                    .ConfigureAwait(false);
            }
        }
    }
}
