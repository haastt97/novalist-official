using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Utilities;
using Novalist.Sdk.Models;
using StreamJsonRpc;

namespace Novalist.Backend.Rpc;

public sealed record WorldSuggestionDto(string CharacterId, string Text, bool Observed);

public sealed partial class TimelineRpc
{
    /// <summary>Read the selected scene's saved analysis without running a model or creating facts.</summary>
    [JsonRpcMethod("timeline/worldSuggestions")]
    public async Task<WorldSuggestionDto[]> WorldSuggestionsAsync(string revision, string sceneId)
    {
        // The analysis store uses the scene ID as a filename and spans all drafts.
        if (string.IsNullOrEmpty(sceneId) || sceneId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            return [];
        var projects = _workspace.Projects;
        var history = await WorldHistoryAsync();
        // ResolveScene also sees archived entries. A duplicate there makes
        // the ID ambiguous even if only one copy is visible in the timeline.
        if (revision != history.Revision || history.Scenes.Count(s => s.Id == sceneId) != 1 ||
            projects.ScenesManifest?.Chapters.Values.SelectMany(s => s).Count(s => s.Id == sceneId) != 1) return [];

        var files = _workspace.FileService;
        var record = await new SceneAnalysisStore(projects, files).ReadAsync(sceneId);
        if (record?.SceneId != sceneId || record.SchemaVersion != SceneAnalysisRecord.CurrentSchemaVersion ||
            record.Characters is not { Count: > 0 }) return [];

        // ReadSceneContentAsync may reconcile a moved file. This optional preview
        // must leave a changed manuscript alone, even if its text still matches.
        var chapterGuid = history.Scenes.Single(s => s.Id == sceneId).ChapterGuid;
        var (chapter, scene) = _workspace.ResolveScene(chapterGuid, sceneId);
        var path = projects.GetSceneFilePath(chapter, scene);
        if (!await files.ExistsAsync(path)) return [];
        var content = await files.ReadTextAsync(path);
        if (!FileFrontMatter.TryParse(content, out var marker) || marker.Version != FileFrontMatter.CurrentVersion ||
            marker.Id != sceneId) return [];
        var html = FileFrontMatter.Strip(content);
        bool Matches(string text) => record.SceneContentHash == SceneAnalysisStore.ComputeSceneHash(text);
        if (!Matches(html))
        {
            var plain = TextDiff.StripBlockHtml(html);
            if (!Matches(plain) && !Matches(plain.Trim())) return [];
        }

        var entities = history.Entities.ToLookup(e => e.Id, StringComparer.Ordinal);
        var suggestions = new List<WorldSuggestionDto>();
        foreach (var character in record.Characters)
        {
            if (character?.Presence != ScenePresence.Present || string.IsNullOrWhiteSpace(character.CharacterId)) continue;
            var matches = entities[character.CharacterId];
            if (matches.Count() != 1 || matches.First().Type != "character") continue;
            Add(character.Learned, false);
            Add(character.Observed, true);

            void Add(List<string>? lines, bool observed)
            {
                foreach (var line in lines ?? [])
                    if (line?.Trim() is { Length: > 0 and <= 500 } text)
                        suggestions.Add(new(character.CharacterId, text, observed));
            }
        }
        return [.. suggestions.Distinct()];
    }
}
