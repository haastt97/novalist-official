using System.Security.Cryptography;
using System.Text.Json;
using Novalist.Core.Models;

namespace Novalist.Core.Services;

public partial class EntityService
{
    // ── Images ──────────────────────────────────────────────────────

    /// <summary>
    /// Copies a file into the project's attachment folder and returns its
    /// book-relative path.
    ///
    /// Copied rather than referenced in place: a path into somebody's Downloads
    /// folder is a file that will be gone by the time anyone follows it, and a
    /// project has to stay portable when it is zipped or moved to another
    /// machine.
    /// </summary>
    public Task<string> ImportAttachmentAsync(string sourcePath)
        => ImportAttachmentAsync(sourcePath, isWorldBible: false);

    public async Task<string> ImportAttachmentAsync(string sourcePath, bool isWorldBible)
    {
        var useWorldBible = isWorldBible && WorldBibleRoot != null;
        var baseRoot = useWorldBible ? WorldBibleRoot! : BookRoot;
        var folder = Path.Combine(baseRoot, AttachmentFolder);
        await _files.CreateDirectoryAsync(folder);

        // The same file attached twice is one file. Matched on content rather
        // than name, because a browser saves the third copy as "deed (2).pdf".
        var sourceHash = await ComputeFileHashAsync(sourcePath);
        var sourceFullPath = Path.GetFullPath(sourcePath);
        foreach (var existing in await _files.GetFilesAsync(folder))
        {
            if (string.Equals(Path.GetFullPath(existing), sourceFullPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(await ComputeFileHashAsync(existing), sourceHash, StringComparison.OrdinalIgnoreCase))
                return FormatStoredAttachmentPath(Path.GetFileName(existing), useWorldBible);
        }

        var destName = await UniqueFileNameAsync(folder, Path.GetFileName(sourcePath));
        var destPath = Path.Combine(folder, destName);
        if (!string.Equals(Path.GetFullPath(destPath), sourceFullPath, StringComparison.OrdinalIgnoreCase))
            await _files.WriteBytesAsync(destPath, await _files.ReadBytesAsync(sourcePath));

        return FormatStoredAttachmentPath(destName, useWorldBible);
    }

    private string FormatStoredAttachmentPath(string fileName, bool useWorldBible)
    {
        var relative = Path.Combine(AttachmentFolder, fileName).Replace('\\', '/');
        return useWorldBible
            ? "./" + Path.Combine(Project.WorldBibleFolder, relative).Replace('\\', '/')
            : relative;
    }

    /// <summary>Where attachments live inside a book.</summary>
    public const string AttachmentFolder = "Attachments";

    public string GetAttachmentFullPath(string relativePath)
        => ResolveAttachmentPath(relativePath).FullPath;

    public string ResolveProjectRelativeAttachment(string relativePath)
    {
        var (projectRoot, full) = ResolveAttachmentPath(relativePath);
        return Path.GetRelativePath(projectRoot, full).Replace('\\', '/');
    }

    private (string ProjectRoot, string FullPath) ResolveAttachmentPath(string relativePath)
    {
        var projectRoot = _projectService.ProjectRoot
            ?? throw new InvalidOperationException("No project loaded.");
        var normalized = relativePath.Replace('\\', '/');
        if (normalized.StartsWith("./", StringComparison.Ordinal))
            return (projectRoot, Path.Combine(projectRoot, normalized[2..]));
        return (projectRoot, Path.Combine(BookRoot, normalized));
    }

    /// <summary>
    /// A name nothing in the folder already has. Suffixes rather than
    /// overwrites: two different files called scan.pdf are two files.
    /// </summary>
    private async Task<string> UniqueFileNameAsync(string folder, string fileName)
    {
        if (!await _files.ExistsAsync(Path.Combine(folder, fileName))) return fileName;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var n = 2; ; n++)
        {
            var candidate = $"{stem}-{n}{extension}";
            if (!await _files.ExistsAsync(Path.Combine(folder, candidate))) return candidate;
        }
    }
}
