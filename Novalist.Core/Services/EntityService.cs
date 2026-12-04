using System.Security.Cryptography;
using System.Text.Json;
using Novalist.Core.Models;

namespace Novalist.Core.Services;

public partial class EntityService : IEntityService
{
    private readonly IProjectService _projectService;
    private readonly IFileService _files;
    private readonly Func<string, string?>? _resolveReadPath;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public EntityService(IProjectService projectService) : this(projectService, null) { }

    internal EntityService(IProjectService projectService, Func<string, string?>? resolveReadPath)
    {
        _projectService = projectService;
        _files = ProjectFiles.For(projectService);
        _resolveReadPath = resolveReadPath;
    }

    private string BookRoot => _projectService.ActiveBookRoot
        ?? throw new InvalidOperationException("No book active.");

    private string? WorldBibleRoot => _projectService.WorldBibleRoot;

    private BookData Book => _projectService.ActiveBook
        ?? throw new InvalidOperationException("No book active.");

    private ProjectMetadata Project => _projectService.CurrentProject
        ?? throw new InvalidOperationException("No project loaded.");

    // ── Characters ──────────────────────────────────────────────────

    public Task<List<CharacterData>> LoadCharactersAsync() => LoadCharactersAsync(CancellationToken.None);

    public Task<List<CharacterData>> LoadCharactersAsync(CancellationToken cancellationToken)
        => LoadEntitiesMergedAsync<CharacterData>(Book.CharacterFolder, Project.CharacterFolder, cancellationToken);

    public Task SaveCharacterAsync(CharacterData character)
        => SaveEntityAsync(Book.CharacterFolder, Project.CharacterFolder, character.Id, character, character.IsWorldBible);

    public Task DeleteCharacterAsync(string id, bool isWorldBible = false)
        => DeleteEntityAsync(isWorldBible ? Project.CharacterFolder : Book.CharacterFolder, id, isWorldBible);

    // ── Locations ───────────────────────────────────────────────────

    public Task<List<LocationData>> LoadLocationsAsync() => LoadLocationsAsync(CancellationToken.None);

    public Task<List<LocationData>> LoadLocationsAsync(CancellationToken cancellationToken)
        => LoadEntitiesMergedAsync<LocationData>(Book.LocationFolder, Project.LocationFolder, cancellationToken);

    public Task SaveLocationAsync(LocationData location)
        => SaveEntityAsync(Book.LocationFolder, Project.LocationFolder, location.Id, location, location.IsWorldBible);

    public Task DeleteLocationAsync(string id, bool isWorldBible = false)
        => DeleteEntityAsync(isWorldBible ? Project.LocationFolder : Book.LocationFolder, id, isWorldBible);

    // ── Items ───────────────────────────────────────────────────────

    public Task<List<ItemData>> LoadItemsAsync() => LoadItemsAsync(CancellationToken.None);

    public Task<List<ItemData>> LoadItemsAsync(CancellationToken cancellationToken)
        => LoadEntitiesMergedAsync<ItemData>(Book.ItemFolder, Project.ItemFolder, cancellationToken);

    public Task SaveItemAsync(ItemData item)
        => SaveEntityAsync(Book.ItemFolder, Project.ItemFolder, item.Id, item, item.IsWorldBible);

    public Task DeleteItemAsync(string id, bool isWorldBible = false)
        => DeleteEntityAsync(isWorldBible ? Project.ItemFolder : Book.ItemFolder, id, isWorldBible);

    // ── Lore ────────────────────────────────────────────────────────

    public Task<List<LoreData>> LoadLoreAsync() => LoadLoreAsync(CancellationToken.None);

    public Task<List<LoreData>> LoadLoreAsync(CancellationToken cancellationToken)
        => LoadEntitiesMergedAsync<LoreData>(Book.LoreFolder, Project.LoreFolder, cancellationToken);

    public Task SaveLoreAsync(LoreData lore)
        => SaveEntityAsync(Book.LoreFolder, Project.LoreFolder, lore.Id, lore, lore.IsWorldBible);

    public Task DeleteLoreAsync(string id, bool isWorldBible = false)
        => DeleteEntityAsync(isWorldBible ? Project.LoreFolder : Book.LoreFolder, id, isWorldBible);

    // ── World Bible move operations ─────────────────────────────────

    public async Task MoveEntityToWorldBibleAsync(EntityType type, string id)
    {
        if (WorldBibleRoot == null) return;

        var (bookFolder, wbFolder) = GetEntityFolders(type);
        var sourceDir = Path.Combine(BookRoot, bookFolder);
        var destDir = Path.Combine(WorldBibleRoot, wbFolder);
        await _files.CreateDirectoryAsync(destDir);

        await MoveFileToWorldBibleAsync(
            Path.Combine(sourceDir, $"{id}.json"),
            Path.Combine(destDir, $"{id}.json"));
    }

    public async Task MoveEntityToBookAsync(EntityType type, string id)
    {
        if (WorldBibleRoot == null) return;

        var (bookFolder, wbFolder) = GetEntityFolders(type);
        var sourceDir = Path.Combine(WorldBibleRoot, wbFolder);
        var destDir = Path.Combine(BookRoot, bookFolder);
        await _files.CreateDirectoryAsync(destDir);

        var sourceFile = Path.Combine(sourceDir, $"{id}.json");
        var destFile = Path.Combine(destDir, $"{id}.json");

        if (await _files.ExistsAsync(sourceFile))
            await _files.MoveFileAsync(sourceFile, destFile);

        await Task.CompletedTask;
    }

    // ── Custom entities ─────────────────────────────────────────────

    public Task<List<CustomEntityData>> LoadCustomEntitiesAsync(string entityTypeKey)
        => LoadCustomEntitiesAsync(entityTypeKey, CancellationToken.None);

    public Task<List<CustomEntityData>> LoadCustomEntitiesAsync(string entityTypeKey, CancellationToken cancellationToken)
    {
        var typeDef = GetCustomEntityTypeOrThrow(entityTypeKey);
        var wbFolder = typeDef.FolderName;
        return LoadEntitiesMergedAsync<CustomEntityData>(typeDef.FolderName, wbFolder, cancellationToken);
    }

    public Task SaveCustomEntityAsync(CustomEntityData entity)
    {
        var typeDef = GetCustomEntityTypeOrThrow(entity.EntityTypeKey);
        foreach (var field in typeDef.DefaultFields.Where(field => field.Type == CustomPropertyType.EntityRefList))
            if (entity.Fields.TryGetValue(field.Key, out var value))
                entity.Fields[field.Key] = System.Text.Json.JsonSerializer.Serialize(EntityReferenceList.Parse(value));
        return SaveEntityAsync(typeDef.FolderName, typeDef.FolderName, entity.Id, entity, entity.IsWorldBible);
    }

    public Task DeleteCustomEntityAsync(string entityTypeKey, string id, bool isWorldBible = false)
    {
        var typeDef = GetCustomEntityTypeOrThrow(entityTypeKey);
        return DeleteEntityAsync(isWorldBible ? typeDef.FolderName : typeDef.FolderName, id, isWorldBible);
    }

    public async Task MoveCustomEntityToWorldBibleAsync(string entityTypeKey, string id)
    {
        if (WorldBibleRoot == null) return;

        var typeDef = GetCustomEntityTypeOrThrow(entityTypeKey);
        var sourceDir = Path.Combine(BookRoot, typeDef.FolderName);
        var destDir = Path.Combine(WorldBibleRoot, typeDef.FolderName);
        await _files.CreateDirectoryAsync(destDir);

        await MoveFileToWorldBibleAsync(
            Path.Combine(sourceDir, $"{id}.json"),
            Path.Combine(destDir, $"{id}.json"));
    }

    private async Task MoveFileToWorldBibleAsync(string sourceFile, string destFile)
    {
        if (!await _files.ExistsAsync(sourceFile)) return;
        var json = await _files.ReadTextAsync(sourceFile);
        var rewritten = RewriteMediaPathsForWorldBible(json);
        await _files.MoveFileAsync(sourceFile, destFile);
        if (rewritten != null)
            await _files.WriteTextAsync(destFile, rewritten);
    }

    private string? RewriteMediaPathsForWorldBible(string json)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject node)
            return null;

        var changed = RewritePathArray(node["images"] as System.Text.Json.Nodes.JsonArray, ToWorldBibleImagePath);
        changed |= RewritePathArray(node["attachments"] as System.Text.Json.Nodes.JsonArray, ToWorldBibleAttachmentPath);
        if (node["chapterOverrides"] is System.Text.Json.Nodes.JsonArray overrides)
        {
            foreach (var ovr in overrides.OfType<System.Text.Json.Nodes.JsonObject>())
                changed |= RewritePathArray(ovr["images"] as System.Text.Json.Nodes.JsonArray, ToWorldBibleImagePath);
        }
        return changed ? node.ToJsonString(JsonOptions) : null;
    }

    private static bool RewritePathArray(System.Text.Json.Nodes.JsonArray? items, Func<string, string> rewrite)
    {
        if (items == null) return false;
        var changed = false;
        foreach (var obj in items.OfType<System.Text.Json.Nodes.JsonObject>())
        {
            var path = obj["path"]?.GetValue<string>();
            if (string.IsNullOrEmpty(path)) continue;
            var updated = rewrite(path);
            if (string.Equals(updated, path, StringComparison.Ordinal)) continue;
            obj["path"] = updated;
            changed = true;
        }
        return changed;
    }

    private string ToWorldBibleImagePath(string path) =>
        path.Replace('\\', '/').StartsWith("./", StringComparison.Ordinal)
            ? path
            : "./" + ResolveProjectRelativeImage(path);

    private string ToWorldBibleAttachmentPath(string path) =>
        path.Replace('\\', '/').StartsWith("./", StringComparison.Ordinal)
            ? path
            : "./" + ResolveProjectRelativeAttachment(path);

    public async Task MoveCustomEntityToBookAsync(string entityTypeKey, string id)
    {
        if (WorldBibleRoot == null) return;

        var typeDef = GetCustomEntityTypeOrThrow(entityTypeKey);
        var sourceDir = Path.Combine(WorldBibleRoot, typeDef.FolderName);
        var destDir = Path.Combine(BookRoot, typeDef.FolderName);
        await _files.CreateDirectoryAsync(destDir);

        var sourceFile = Path.Combine(sourceDir, $"{id}.json");
        var destFile = Path.Combine(destDir, $"{id}.json");

        if (await _files.ExistsAsync(sourceFile))
            await _files.MoveFileAsync(sourceFile, destFile);

        await Task.CompletedTask;
    }

    public List<CustomEntityTypeDefinition> GetCustomEntityTypes()
        => Project.CustomEntityTypes;

    public async Task SaveCustomEntityTypeAsync(CustomEntityTypeDefinition definition)
    {
        foreach (var field in definition.DefaultFields.Where(field => field.Type == CustomPropertyType.EntityRefList))
            field.DefaultValue = System.Text.Json.JsonSerializer.Serialize(EntityReferenceList.Parse(field.DefaultValue));
        var existing = Project.CustomEntityTypes.FindIndex(t =>
            string.Equals(t.TypeKey, definition.TypeKey, StringComparison.Ordinal));
        if (existing >= 0)
            Project.CustomEntityTypes[existing] = definition;
        else
            Project.CustomEntityTypes.Add(definition);

        await _projectService.SaveProjectAsync();
    }

    public async Task DeleteCustomEntityTypeAsync(string typeKey)
    {
        Project.CustomEntityTypes.RemoveAll(t =>
            string.Equals(t.TypeKey, typeKey, StringComparison.Ordinal));
        await _projectService.SaveProjectAsync();
    }

    private CustomEntityTypeDefinition GetCustomEntityTypeOrThrow(string typeKey)
        => Project.CustomEntityTypes.FirstOrDefault(t =>
               string.Equals(t.TypeKey, typeKey, StringComparison.Ordinal))
           ?? throw new InvalidOperationException($"Unknown custom entity type: {typeKey}");
}
