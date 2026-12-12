#if NOVALIST_COLLABORATION
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Novalist.Core.Models;
using Novalist.Core.Utilities;
using Novalist.Sync.Client;
using Novalist.Sync.Client.UserSync;

namespace Novalist.Backend;

internal sealed partial class ProjectSyncWorkspace
{
    private sealed record IncomingScene(string Path, byte[] Bytes, JsonObject Metadata, int WordCount);

    private sealed record ScenePlan(SceneReview Review, string LocalHash, string ManifestPath,
        JsonObject LocalManifest, Dictionary<string, IncomingScene> Incoming)
    {
        public static ScenePlan Blocked(string reason, string[]? missingLocal = null, string[]? missingRemote = null)
            => new(new(null, [], reason, missingLocal, missingRemote), "", "", new(), []);

        public Dictionary<string, byte[]> Resolve(SceneChoice[] choices)
        {
            var conflicts = Review.Scenes.Where(s => s.Change == "both").Select(s => s.SceneId).ToHashSet();
            if (choices.Length != conflicts.Count ||
                choices.Any(c => c.Keep is not ("local" or "remote") || !conflicts.Remove(c.SceneId)))
                throw new InvalidOperationException("Choose exactly one version of every overlapping scene.");

            var picks = choices.ToDictionary(c => c.SceneId, c => c.Keep);
            var replacements = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var (id, scene) in Incoming)
            {
                if (picks.GetValueOrDefault(id) == "local") continue;
                replacements.Add(scene.Path, scene.Bytes);
                scene.Metadata["wordCount"] = scene.WordCount;
            }
            if (replacements.Count != 0)
                replacements.Add(ManifestPath, JsonSerializer.SerializeToUtf8Bytes(LocalManifest,
                    new JsonSerializerOptions { WriteIndented = true }));
            return replacements;
        }
    }

    private async Task<ScenePlan> CompareFilesAsync(string root, Stream original, Stream local, Stream remote,
        string localHash, string token, CancellationToken ct)
    {
        var projects = workspace.Projects;
        string Relative(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
        var draft = Relative(projects.ActiveDraftRoot!);
        var manifestPath = draft + "/scenes.json";
        var acts = draft + "/acts.json";
        original.Position = local.Position = remote.Position = 0;
        using var before = new ZipArchive(original, ZipArchiveMode.Read, leaveOpen: true);
        using var here = new ZipArchive(local, ZipArchiveMode.Read, leaveOpen: true);
        using var there = new ZipArchive(remote, ZipArchiveMode.Read, leaveOpen: true);
        var archives = new[] { before, here, there };
        var maps = new List<Dictionary<string, CheckpointFile>>();
        foreach (var archive in archives)
        {
            var manifest = await ProjectCheckpoint.ReadManifestAsync(archive, UserSyncCheckpoint.MaxArchiveBytes, ct);
            maps.Add(manifest.Files.ToDictionary(file => file.Path, StringComparer.Ordinal));
        }
        var changed = maps.SelectMany(m => m.Keys).ToHashSet(StringComparer.Ordinal);
        changed.RemoveWhere(path => maps[0].GetValueOrDefault(path) == maps[1].GetValueOrDefault(path)
            && maps[0].GetValueOrDefault(path) == maps[2].GetValueOrDefault(path));
        changed.Add(manifestPath);

        // A deleted scene's file name can be reused. Check stable scene IDs as
        // well as missing paths, before the broader structural-change checks.
        const int maxReviewBytes = 32 * 1024 * 1024;
        var metadata = new List<JsonObject>();
        if (maps.All(m => m.ContainsKey(manifestPath)) && maps.Sum(m => m[manifestPath].Length) <= maxReviewBytes)
            for (var i = 0; i < archives.Length; i++)
                metadata.Add(JsonNode.Parse(await ReadVerifiedAsync(archives[i], maps[i][manifestPath], ct))!.AsObject());

        string[] Missing(int side)
        {
            var missing = new List<string>();
            if (metadata.Count != 0)
            {
                static IEnumerable<JsonObject> Scenes(JsonObject manifest) => manifest["chapters"]!.AsObject()
                    .SelectMany(chapter => chapter.Value!.AsArray().OfType<JsonObject>());
                var remaining = Scenes(metadata[side]).Select(scene => (string?)scene["id"]).ToHashSet();
                foreach (var scene in Scenes(metadata[0]))
                    if (scene["id"] is { } id && !remaining.Contains((string?)id))
                        missing.Add($"{scene["title"]} · {id}");
            }
            return [.. missing.Concat(maps[0].Keys.Where(path => !maps[side].ContainsKey(path))).Take(20)];
        }
        var missingLocal = Missing(1);
        var missingRemote = Missing(2);
        if (missingLocal.Length != 0 || missingRemote.Length != 0)
            return ScenePlan.Blocked("deletion", missingLocal, missingRemote);

        // Opening a fresh project can materialize an empty acts list. A real
        // addition or removal, including deleting an existing list, is structural.
        if (!maps[0].ContainsKey(acts) && changed.Remove(acts))
        {
            for (var i = 1; i < archives.Length; i++)
                if (maps[i].TryGetValue(acts, out var file) && (file.Length > 1024 ||
                    JsonNode.Parse(await ReadVerifiedAsync(archives[i], file, ct)) is not JsonArray { Count: 0 }))
                    return ScenePlan.Blocked("structure");
        }

        // An absent settings file and a newly materialised empty object are
        // equivalent. Never ignore an actual value, or a removed settings file.
        const string settingsPath = ".novalist/settings.json";
        if (!maps[0].ContainsKey(settingsPath) && changed.Remove(settingsPath))
        {
            for (var i = 1; i < archives.Length; i++)
                if (maps[i].TryGetValue(settingsPath, out var settingsFile) && (settingsFile.Length > 1024 ||
                    JsonNode.Parse(await ReadVerifiedAsync(archives[i], settingsFile, ct)) is not JsonObject { Count: 0 }))
                    return ScenePlan.Blocked("structure");
        }

        var scenes = new Dictionary<string, (ChapterData Chapter, SceneData Scene)>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chapter in projects.GetChaptersOrdered())
            foreach (var scene in projects.GetScenesForChapter(chapter.Guid).Where(s => s.ArchivedAt == null))
                if (string.IsNullOrWhiteSpace(scene.Id) || !ids.Add(scene.Id) ||
                    !scenes.TryAdd(Relative(projects.GetSceneFilePath(chapter, scene)), (chapter, scene)))
                    return ScenePlan.Blocked("identity");

        if (changed.Any(path => path != manifestPath && !scenes.ContainsKey(path) || maps.Any(m => !m.ContainsKey(path))))
            return ScenePlan.Blocked("structure");
        // Size caps apply only to changed prose and scene metadata. Maps,
        // artwork and research are streamed when building the final archive.
        if (changed.Count > 201 || maps.Sum(m => changed.Sum(path => m[path].Length)) > maxReviewBytes)
            return ScenePlan.Blocked("size");

        var rows = new List<SceneChange>();
        var incoming = new Dictionary<string, IncomingScene>();
        foreach (var (path, (chapter, scene)) in scenes)
        {
            if (!changed.Contains(path)) continue;
            var bytes = new byte[3][];
            var text = new string[3];
            var entries = new JsonObject[3];
            for (var i = 0; i < archives.Length; i++)
            {
                var chapterScenes = metadata[i]["chapters"]?[chapter.Guid] as JsonArray;
                var matches = chapterScenes?.OfType<JsonObject>().Where(entry =>
                    (string?)entry["id"] == scene.Id && (string?)entry["fileName"] == scene.FileName).ToList();
                if (matches is not { Count: 1 }) return ScenePlan.Blocked("identity");
                entries[i] = matches[0];
                bytes[i] = await ReadVerifiedAsync(archives[i], maps[i][path], ct);
                var html = new UTF8Encoding(false, true).GetString(bytes[i]).TrimStart('\uFEFF');
                if (!FileFrontMatter.TryParse(html, out var marker) || marker.Id != scene.Id ||
                    marker.Version != FileFrontMatter.CurrentVersion) return ScenePlan.Blocked("identity");
                text[i] = TextDiff.StripBlockHtml(FileFrontMatter.Strip(html)).Trim();
            }

            // The editor persists a derived count with every prose save.
            // Ignore only that field, and only on the scenes whose files changed.
            entries[0]["wordCount"] = entries[1]["wordCount"]?.DeepClone();
            entries[2]["wordCount"] = entries[1]["wordCount"]?.DeepClone();
            var change = maps[1][path] == maps[2][path] ? "same"
                : maps[1][path] == maps[0][path] ? "remote"
                : maps[2][path] == maps[0][path] ? "local" : "both";
            if (change is "remote" or "both")
                incoming.Add(scene.Id, new(path, bytes[2], entries[1], Workspace.CountWords(text[2])));
            // Both writers can make the same first edit. Centre their excerpts
            // on where they diverge, even when the baseline is much shorter.
            var left = change == "both" && text[1] != text[2] ? text[1] : text[0];
            var right = change == "local" ? text[1] : text[2];
            var offset = 0;
            var sharedLength = Math.Min(left.Length, right.Length);
            while (offset < sharedLength && left[offset] == right[offset]) offset++;
            string Preview(string value)
            {
                var start = Math.Max(0, Math.Min(offset, value.Length) - 120);
                var end = Math.Min(value.Length, start + 520);
                if (start > 0 && char.IsLowSurrogate(value[start])) start--;
                if (end < value.Length && char.IsLowSurrogate(value[end])) end++;
                return (start == 0 ? "" : "…") + value[start..end] + (end == value.Length ? "" : "…");
            }
            rows.Add(new(scene.Id, chapter.Title, scene.Title, change, Preview(text[0]), Preview(text[1]), Preview(text[2])));
        }
        if (rows.Count == 0 || !JsonNode.DeepEquals(metadata[0], metadata[1]) || !JsonNode.DeepEquals(metadata[0], metadata[2]))
            return ScenePlan.Blocked("metadata");
        return new ScenePlan(new(token, [.. rows], null), localHash, manifestPath, metadata[1], incoming);
    }

    private static async Task<byte[]> ReadVerifiedAsync(ZipArchive archive, CheckpointFile file, CancellationToken ct)
    {
        var entry = archive.GetEntry("files/" + file.Path);
        if (entry?.Length != file.Length) throw new InvalidDataException("A file is missing or incomplete in the sync revision.");
        await using var source = entry.Open();
        var content = new byte[file.Length];
        await source.ReadExactlyAsync(content, ct);
        if (!string.Equals(file.Sha256, Convert.ToHexString(SHA256.HashData(content)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The scene does not match the sync revision.");
        return content;
    }
}
#endif
