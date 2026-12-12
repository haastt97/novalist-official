using Novalist.Core.Models;

namespace Novalist.Core.Services;

/// <summary>Run the same checks against a live manuscript or an isolated proposed revision.</summary>
public static class ManuscriptContinuity
{
    public static async Task<(IReadOnlyList<ContinuityFinding> Findings, HashSet<string> Disabled)> AnalyseAsync(IProjectService projects)
    {
        var entities = new EntityService(projects);

        // Reading order is the spine of two of the three rules, so it is built
        // once and everything else is looked up against it.
        var clock = new StoryClock(projects.ActiveBook);
        var scenes = new List<GateScene>();
        var scopes = new EntityStateScopes(projects);
        var sceneIndices = new Dictionary<string, int>(StringComparer.Ordinal);
        var chapterStarts = new Dictionary<string, int>(StringComparer.Ordinal);
        var index = 0;
        foreach (var chapter in projects.GetChaptersOrdered())
        {
            foreach (var scene in projects.GetScenesForChapter(chapter.Guid))
            {
                if (scene.ArchivedAt != null) continue;
                var time = clock.ResolveNext(chapter, scene);
                var date = time.Start == null ? null : time.StartLabel;
                scenes.Add(new GateScene(
                    chapter.Guid, scene.Id, index, [.. scene.Cast ?? []], date, scene.NarrativeMode, time.Start));
                sceneIndices[scene.Id] = index;
                chapterStarts.TryAdd(chapter.Guid, index);
                index++;
            }
        }

        int? ReadingIndexOf(string chapter, string? scene)
        {
            if (!string.IsNullOrWhiteSpace(scene))
                return scopes.Scene(chapter, scene) is { } target && sceneIndices.TryGetValue(target.Id, out var exact)
                    ? exact : null;
            return scopes.Chapter(chapter) is { } owner && chapterStarts.TryGetValue(owner.Guid, out var start)
                ? start : null;
        }

        var all = new List<IEntityData>();
        all.AddRange(await entities.LoadCharactersAsync());
        all.AddRange(await entities.LoadLocationsAsync());
        all.AddRange(await entities.LoadItemsAsync());
        all.AddRange(await entities.LoadLoreAsync());
        foreach (var type in entities.GetCustomEntityTypes())
            all.AddRange(await entities.LoadCustomEntitiesAsync(type.TypeKey));

        var gateEntities = all
            .Select(e => new GateEntity(
                e.Id,
                e.DisplayName,
                ContinuityGates.GoneFrom(e.StateOverrides ?? [], ReadingIndexOf)))
            .ToList();

        var disabled = new HashSet<string>(
            projects.ProjectSettings.DisabledContinuityRules ?? [], StringComparer.Ordinal);
        var findings = ContinuityGates.Run(scenes, gateEntities, disabled);

        return (findings, disabled);
    }
}
