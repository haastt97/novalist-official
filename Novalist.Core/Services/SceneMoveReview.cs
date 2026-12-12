using System.Text.Json;
using Novalist.Core.Models;
using Novalist.Core.Utilities;

namespace Novalist.Core.Services;

public sealed record SceneMovePreview(string Token, MoveDifference[] Changes, MoveEvidence[] Evidence);
public sealed record MoveDifference(string Status, string Rule, string SceneId, string Subject,
    string? Before, string? After, string? PreviousSource, string? NextSource);
public sealed record MoveEvidence(string SceneId, string Chapter, string Title, string Text);

/// <summary>Compare the two orders by stable identity. A change in row number alone is never a warning.</summary>
internal static class SceneMoveReview
{
    private sealed record Key(string SceneId, string Rule, string? Id);
    private sealed record Value(string Subject, string Detail, string? Source);

    private static async Task<Dictionary<Key, Value>> CaptureAsync(ProjectService project)
    {
        var rows = new Dictionary<Key, Value>();
        var (findings, _) = await ManuscriptContinuity.AnalyseAsync(project);
        foreach (var f in findings)
            rows[new(f.SceneId, f.RuleId, f.EntityId)] = new(f.Subject, f.Detail, f.RelatedSceneId);
        foreach (var promise in new PromiseService(project).Report())
            if (promise.State == PromiseState.OutOfOrder)
                rows[new(promise.SceneId, "payoff", promise.PromiseId)] = new(promise.Label, "", promise.PayoffSceneId);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? anchor = null;
        foreach (var (_, scene, time) in StoryClock.InReadingOrder(project.ActiveBook!, project.ScenesManifest))
        {
            // A link can point in either direction. Compare relative order, not
            // position, so the same pass covers the moved scene and its backlinks.
            foreach (var link in scene.Links ?? [])
                if (string.Equals(link.Kind, LinkKinds.Scene, StringComparison.OrdinalIgnoreCase))
                    rows[new(scene.Id, "linkOrder", link.TargetId)] =
                        new(link.Note, seen.Contains(link.TargetId) ? "after" : "before", link.TargetId);
            seen.Add(scene.Id);
            rows[new(scene.Id, "date", null)] = new("", time.Display, time.Derived ? anchor : null);
            if (time.Start != null) anchor = scene.Id;
        }
        return rows;
    }

    internal static async Task<SceneMovePreview> CompareAsync(ProjectService before, ProjectService after,
        MoveScenesCommand command, CancellationToken ct)
    {
        var original = await CaptureAsync(before);
        var proposed = await CaptureAsync(after);
        var changes = new List<MoveDifference>();
        var needed = command.SceneIds.ToHashSet(StringComparer.Ordinal);
        foreach (var key in original.Keys.Union(proposed.Keys))
        {
            var old = original.GetValueOrDefault(key);
            var next = proposed.GetValueOrDefault(key);
            if (old == next || (key.Rule == "date" && old?.Detail == next?.Detail)) continue;
            changes.Add(new(old == null ? "added" : next == null ? "resolved" : "changed",
                key.Rule, key.SceneId, (old ?? next!).Subject, old?.Detail, next?.Detail, old?.Source, next?.Source));
            needed.Add(key.SceneId);
            if (old?.Source is { } prior) needed.Add(prior);
            if (next?.Source is { } following) needed.Add(following);
        }

        // Bind the review to the destination, draft, reading order, warnings and the text the writer inspected.
        // A long chain of date shifts can reference one anchor many times. Read each scene only once.
        var evidence = new List<MoveEvidence>();
        var hashes = new List<string>();
        var book = before.ActiveBook!;
        // A review must never invoke the editor's on-read identity repair.
        var reader = new SceneDocumentReader(before, before.FileService);
        foreach (var chapter in before.GetChaptersOrdered())
            foreach (var scene in before.GetScenesForChapter(chapter.Guid))
            {
                ct.ThrowIfCancellationRequested();
                if (!needed.Contains(scene.Id)) continue;
                var reference = new SceneRef(book.Id, book.ActiveDraftId, chapter.Guid, scene.Id);
                var document = new ResolvedWritingScene(reference, book, chapter, scene, before.ScenesManifest!,
                    before.ActiveDraftRoot!, before.GetSceneFilePath(chapter, scene));
                var snapshot = await reader.ReadResolvedAsync(document, ct);
                hashes.Add(snapshot.Hash);
                evidence.Add(new(scene.Id, chapter.Title, scene.Title, TextDiff.StripHtml(snapshot.Html)));
            }
        var token = ContentHasher.Hash(JsonSerializer.Serialize(new
        {
            before.ActiveBook!.Id, before.ActiveBook.ActiveDraftId,
            command.SceneIds, command.TargetChapterGuid, command.BeforeSceneId,
            Order = before.GetChaptersOrdered().Select(chapter => new
            {
                chapter.Guid, Scenes = before.GetScenesForChapter(chapter.Guid).Select(scene => scene.Id)
            }),
            Rows = original.ToArray(), Changes = changes, Evidence = evidence, Hashes = hashes
        }));
        return new(token, changes.ToArray(), evidence.ToArray());
    }
}
