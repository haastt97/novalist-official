using Novalist.Core.Models;

namespace Novalist.Core.Services;

/// <summary>
/// Resolves Codex state references against one active manuscript. A stable scene
/// ID follows a move. A legacy title is only meaningful in its original chapter
/// and only when unique. Never reinterpret a missing ID as a title.
/// </summary>
public sealed class EntityStateScopes
{
    private readonly Dictionary<string, ChapterData> _chapters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChapterData?> _chapterTitles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SceneData?> _scenes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, SceneData?>> _titles = new(StringComparer.Ordinal);

    public EntityStateScopes(IProjectService projects)
    {
        foreach (var chapter in projects.ActiveBook?.Chapters ?? [])
        {
            _chapters[chapter.Guid] = chapter;
            if (!_chapterTitles.TryAdd(chapter.Title, chapter)) _chapterTitles[chapter.Title] = null;
            var titles = _titles[chapter.Guid] = new(StringComparer.OrdinalIgnoreCase);
            foreach (var scene in projects.ScenesManifest?.Chapters.GetValueOrDefault(chapter.Guid) ?? [])
            {
                if (scene.ArchivedAt != null) continue;
                if (!_scenes.TryAdd(scene.Id, scene)) _scenes[scene.Id] = null;
                if (!titles.TryAdd(scene.Title, scene)) titles[scene.Title] = null;
            }
        }
    }

    public ChapterData? Chapter(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (_chapters.TryGetValue(key, out var chapter)) return chapter;
        return Guid.TryParse(key, out _) ? null : _chapterTitles.GetValueOrDefault(key);
    }

    public SceneData? Scene(string? chapter, string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (_scenes.TryGetValue(key, out var scene)) return scene;
        return Guid.TryParse(key, out _) ? null : ByTitle(chapter, key);
    }

    public SceneData? ByTitle(string? chapter, string? title)
        => title != null && Chapter(chapter) is { } owner
            ? _titles[owner.Guid].GetValueOrDefault(title) : null;
}
