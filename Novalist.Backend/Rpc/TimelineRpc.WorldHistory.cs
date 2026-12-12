using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Novalist.Core.Models;
using Novalist.Core.Services;
using StreamJsonRpc;

namespace Novalist.Backend.Rpc;

public sealed record WorldSceneDto(string Id, string ChapterGuid, string ChapterTitle, string Title,
    int Position, string Date, long? Day, int? Minute, string? NarrativeMode);
public sealed record WorldEntityDto(string Id, string Name, string Type, bool Locked);
public sealed record WorldKnowledgeDto(string CharacterId, string SceneId);
public sealed record WorldLayerDto(string MapId, string? BeforeLayerId, string? AfterLayerId);
public sealed record WorldFactDto(string Id, string EntityId, string Property, string Before, string After,
    string EventSceneId, string? RevealSceneId, WorldKnowledgeDto[] Learners, bool Confirmed,
    WorldLayerDto[]? Layers = null);
public sealed record WorldHistoryDto(string Revision, WorldSceneDto[] Scenes, WorldEntityDto[] Entities,
    WorldFactDto[] Facts, bool ReadOnly);

public sealed partial class TimelineRpc
{
    // A separate per-draft file leaves manuscript and map saves independent.
    // Unknown document shapes are never rewritten by an older application.
    private sealed record WorldHistoryFile(int Version, WorldFactDto[] Facts);
    private static readonly JsonSerializerOptions HistoryJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private string HistoryPath => _workspace.FileService.CombinePath(
        _workspace.Projects.ActiveDraftRoot ?? throw new InvalidOperationException("Open a draft first."),
        "WorldHistory.json");

    [JsonRpcMethod("timeline/worldHistory")]
    public async Task<WorldHistoryDto> WorldHistoryAsync()
    {
        var path = HistoryPath;
        var projects = _workspace.Projects;
        var scenes = StoryClock.InReadingOrder(projects.ActiveBook!, projects.ScenesManifest)
            .Select((row, i) => new WorldSceneDto(row.Scene.Id, row.Chapter.Guid, row.Chapter.Title,
                row.Scene.Title, i + 1, row.Time.StartLabel, row.Time.Start?.Day,
                row.Time.Start?.Time is { } time ? time.Hour * 60 + time.Minute : null, row.Scene.NarrativeMode))
            .ToArray();
        var entities = new List<WorldEntityDto>();
        void Add(string type, IEnumerable<IEntityData> entries) =>
            entities.AddRange(entries.Select(e => new WorldEntityDto(e.Id, e.DisplayName, type, e.Locked)));
        Add("location", await _entities.LoadLocationsAsync());
        Add("character", await _entities.LoadCharactersAsync());
        Add("item", await _entities.LoadItemsAsync());
        Add("lore", await _entities.LoadLoreAsync());
        foreach (var type in _entities.GetCustomEntityTypes())
            Add(type.TypeKey, await _entities.LoadCustomEntitiesAsync(type.TypeKey));

        var raw = await _workspace.FileService.ExistsAsync(path) ? await _workspace.FileService.ReadTextAsync(path) : null;
        var file = raw == null ? new WorldHistoryFile(1, []) : JsonSerializer.Deserialize<WorldHistoryFile>(raw, HistoryJson);
        if (file is not { Version: 1 } || file.Facts.Any(f => f == null || string.IsNullOrWhiteSpace(f.Id)
                || f.Layers?.Any(l => l == null) == true || f.Learners.Any(k => k == null)) || file.Facts.DistinctBy(f => f.Id).Count() != file.Facts.Length)
            throw new InvalidDataException("WorldHistory.json is invalid or newer than this version. It has not been changed.");

        var readOnly = false;
#if NOVALIST_COLLABORATION
        readOnly = _workspace.HasSharedProject;
#endif
        // Bind edits to both the evidence reviewed and the current project.
        var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { path, scenes, raw, projects.ActiveBook!.ActiveDraftId })));
        return new(revision, scenes, [.. entities.OrderBy(e => e.Name)], file.Facts, readOnly);
    }

    [JsonRpcMethod("timeline/changeWorldFact")]
    public async Task<WorldHistoryDto> ChangeWorldFactAsync(string revision, WorldFactDto fact, bool remove = false)
    {
        var history = await WorldHistoryAsync();
        if (history.ReadOnly || revision != history.Revision)
            throw new InvalidOperationException("World history is read-only or has changed. Reload before editing.");

        var saved = history.Facts.ToList();
        var index = saved.FindIndex(f => f.Id == fact.Id);
        if (index < 0 && (remove || fact.Id != ""))
            throw new InvalidOperationException("This fact no longer exists.");
        if (index >= 0 && history.Entities.Any(e => e.Id == saved[index].EntityId && e.Locked))
            throw new InvalidOperationException(EntitiesRpc.LockedMessage);

        if (remove) saved.RemoveAt(index);
        else
        {
            ValidateFact(history, fact);
            var updated = fact with
            {
                Id = index < 0 ? Guid.NewGuid().ToString("N") : fact.Id,
                Property = fact.Property.Trim(), Before = fact.Before.Trim(), After = fact.After.Trim()
            };
            if (index < 0) saved.Add(updated);
            else saved[index] = updated;
        }
        await _workspace.FileService.WriteTextAsync(HistoryPath,
            JsonSerializer.Serialize(new WorldHistoryFile(1, [.. saved]), HistoryJson));
        return await WorldHistoryAsync();
    }

    private static void ValidateFact(WorldHistoryDto history, WorldFactDto fact)
    {
        bool HasScene(string id) => history.Scenes.Count(s => s.Id == id) == 1;
        if (fact.Layers is { } layers && (layers.Any(l => l == null || string.IsNullOrWhiteSpace(l.MapId)
                || l.BeforeLayerId == l.AfterLayerId || l.BeforeLayerId == "" || l.AfterLayerId == "")
                || layers.DistinctBy(l => l.MapId).Count() != layers.Length))
            throw new InvalidOperationException("Choose distinct layers for the two states of each map.");
        if (string.IsNullOrWhiteSpace(fact.Property) || fact.Property.Length > 100 ||
            string.IsNullOrWhiteSpace(fact.After) || fact.After.Length > 500 || fact.Before is not { Length: <= 500 } ||
            history.Entities.Count(e => e.Id == fact.EntityId && !e.Locked) != 1 ||
            !HasScene(fact.EventSceneId) || fact.RevealSceneId != null && !HasScene(fact.RevealSceneId) ||
            fact.Learners == null || fact.Learners.Any(k => k == null || !HasScene(k.SceneId) ||
                history.Entities.Count(e => e.Id == k.CharacterId && e.Type == "character") != 1) ||
            fact.Learners.DistinctBy(k => k.CharacterId).Count() != fact.Learners.Length)
            throw new InvalidOperationException("Choose an unlocked entry, a property, a value and valid scene and character links.");
        if (fact.Confirmed && history.Facts.Any(other => other.Confirmed && other.Id != fact.Id &&
            other.EntityId == fact.EntityId && other.EventSceneId == fact.EventSceneId &&
            other.Property.Equals(fact.Property.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("This property already has a confirmed change in that scene.");
    }
}
