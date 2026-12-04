namespace Novalist.Core.Services;

public sealed partial class WritingOperationJournal
{
    private string CheckedPath(string path)
    {
        if (_files.UsesPhysicalPaths) RequirePhysicalPath(_root, path);
        return path;
    }

    internal static void RequirePhysicalPath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException($"Writing path is outside the project: {path}");
        var current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if (new FileInfo(current).LinkTarget is not null)
                throw new InvalidDataException($"Writing path follows a filesystem link: {current}");
        }
    }
}
