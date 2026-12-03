using Novalist.Core.Models;

namespace Novalist.Core.Services;

public sealed partial class FolderImportService
{
    private async Task ImportImagesAsync(List<EntityImage> images, string sourceFile)
    {
        var scope = EnsureScope();
        foreach (var image in images.ToArray())
        {
            var path = image.Path.Replace('\\', '/');
            // Embedded links are local image references, not arbitrary paths or URLs.
            if (Path.IsPathRooted(path) || path.Contains(':') || path.Split('/').Contains("..")
                || Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".svg" or ".webp"))
            {
                images.Remove(image);
                continue;
            }
            string? source = null;
            var boundary = _root;
            for (var directory = Path.GetDirectoryName(Path.GetFullPath(sourceFile));
                 directory != null && IsWithinRoot(directory, boundary);
                 directory = Path.GetDirectoryName(directory))
            {
                var candidate = Path.Combine(directory, path);
                if (IsSafeContainedPath(candidate, boundary) && await files.ExistsAsync(candidate))
                {
                    source = candidate;
                    break;
                }
                if (directory.Equals(boundary, PathComparison)) break;
            }
            if (source == null)
            {
                // A relocated export can still reference an image already in this book.
                var bookCandidate = Path.Combine(scope.BookRoot, path);
                if (IsSafeContainedPath(bookCandidate, scope.BookRoot) && await files.ExistsAsync(bookCandidate))
                    image.Path = path;
                else
                    images.Remove(image);
                continue;
            }
            if (!_imagePaths.TryGetValue(source, out var imported))
            {
                imported = Path.Combine(scope.Book.ImageFolder, "Imported", Identity("image", source) + Path.GetExtension(source).ToLowerInvariant()).Replace('\\', '/');
                var destination = Path.Combine(scope.BookRoot, imported);
                if (!await files.ExistsAsync(destination)) await files.WriteBytesAsync(destination, await files.ReadBytesAsync(source));
                _imagePaths[source] = imported;
            }
            image.Path = imported;
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool IsWithinRoot(string path, string root)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return fullPath.Equals(fullRoot, PathComparison)
            || fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, PathComparison);
    }

    /// <summary>
    /// Verifies that <paramref name="candidate"/> stays strictly inside
    /// <paramref name="root"/> and that neither it nor any parent directory up
    /// to <paramref name="root"/> is a symlink escaping <paramref name="root"/>,
    /// checked before any existence probe or read.
    /// </summary>
    internal static bool IsSafeContainedPath(
        string candidate, string root, Func<string, string?>? resolveLink = null)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullCandidate = Path.GetFullPath(candidate);
        if (!IsWithinRoot(fullCandidate, fullRoot))
            return false;

        var resolver = resolveLink ?? ResolveOsLink;
        for (var current = fullCandidate;
             current != null && IsWithinRoot(current, fullRoot);
             current = Path.GetDirectoryName(current))
        {
            var resolved = resolver(current);
            if (resolved != null && (resolved.Length == 0 || !IsWithinRoot(resolved, fullRoot)))
                return false;
            if (current.Equals(fullRoot, PathComparison))
                break;
        }
        return true;
    }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    private static string? ResolveOsLink(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget == null) return null;
            var target = info.Attributes.HasFlag(FileAttributes.Directory)
                ? Directory.ResolveLinkTarget(path, returnFinalTarget: true)
                : File.ResolveLinkTarget(path, returnFinalTarget: true);
            return target?.FullName ?? string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }
}
