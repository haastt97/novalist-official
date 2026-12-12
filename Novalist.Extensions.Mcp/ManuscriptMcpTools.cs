using System.ComponentModel;
using ModelContextProtocol.Server;
using Novalist.Sdk.Automation;
using static Novalist.Extensions.Mcp.AutomationToolErrors;

namespace Novalist.Extensions.Mcp;

internal sealed class ManuscriptMcpTools(IAutomationSession scope)
{
    internal const string ProposeSceneEditsName = "propose_scene_edits";
    internal const string ReplaceSceneTextName = "replace_scene_text";

    [McpServerTool(Name = "book_info", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Get the book and draft this connection can read.")]
    public Task<BookInfo> BookInfo(CancellationToken cancellationToken) => TranslateAsync(() => scope.GetBookAsync(cancellationToken));

    [McpServerTool(Name = "list_chapters", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("List chapters in manuscript order. Pass nextOffset to continue, up to 100 chapters per page.")]
    public Task<ItemPage<ChapterInfo>> ListChapters(CancellationToken cancellationToken, int offset = 0, int limit = 50)
        => TranslateAsync(() => scope.ListChaptersAsync(offset, limit, cancellationToken));

    [McpServerTool(Name = "list_scenes", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("List shareable scenes in chapter order. Pass nextOffset to continue, up to 100 scenes per page.")]
    public Task<ItemPage<SceneInfo>> ListScenes(
        [Description("Chapter ID from list_chapters.")] string chapterId,
        CancellationToken cancellationToken, int offset = 0, int limit = 50)
        => TranslateAsync(() => scope.ListScenesAsync(chapterId, offset, limit, cancellationToken));

    [McpServerTool(Name = "read_scene", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read a page of saved scene prose as plain text. Pass nextOffset to continue. Restart at zero if contentHash changes. Use sceneRevision for edits.")]
    public Task<TextPage> ReadScene(
        [Description("Chapter ID from list_chapters.")] string chapterId,
        [Description("Scene ID from list_scenes.")] string sceneId,
        CancellationToken cancellationToken, int offset = 0,
        [Description("Maximum UTF-16 units, from 1 to 4000. A single supplementary character needs two units.")] int limit = 4000)
        => TranslateAsync(() => scope.ReadSceneAsync(chapterId, sceneId, offset, limit, cancellationToken));

    [McpServerTool(Name = ProposeSceneEditsName, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Submit 1 to 20 exact replacements to the author's Inbox for review. This never edits prose. Requires Propose only access.")]
    public Task<ProposalReceipt> ProposeSceneEdits(
        [Description("For each change supply chapterId, sceneId, sceneRevision from read_scene, originalText (unique, single line), replacementText (single line, empty for deletion) and reason. Passages in a batch must not overlap.")] SceneEditProposal[] edits,
        CancellationToken cancellationToken)
        => TranslateAsync(() => scope.ProposeSceneEditsAsync(edits, cancellationToken));

    [McpServerTool(Name = ReplaceSceneTextName, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Replace one exact, case-sensitive passage in a saved scene. Write access must be enabled in Novalist. A snapshot is saved before editing.")]
    public Task<SceneEditResult> ReplaceSceneText(
        [Description("Chapter ID from list_chapters.")] string chapterId,
        [Description("Scene ID from list_scenes.")] string sceneId,
        [Description("The sceneRevision from read_scene. Read the scene again after each edit.")] string sceneRevision,
        [Description("Unique single-line passage to replace. Empty is accepted only for a blank scene.")] string originalText,
        [Description("Plain single-line replacement. An empty replacement removes the passage.")] string replacementText,
        CancellationToken cancellationToken)
        => TranslateAsync(() => scope.ReplaceSceneTextAsync(chapterId, sceneId, sceneRevision, originalText, replacementText, cancellationToken));

    [McpServerTool(Name = "read_scene_codex", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read a page of AI-eligible Codex entries for a saved scene. Pass nextOffset to continue. Restart at zero if contentHash changes.")]
    public Task<TextPage> ReadSceneCodex(
        [Description("Chapter ID from list_chapters.")] string chapterId,
        [Description("Scene ID from list_scenes.")] string sceneId,
        CancellationToken cancellationToken, int offset = 0,
        [Description("Maximum UTF-16 units, from 1 to 4000. A single supplementary character needs two units.")] int limit = 4000)
        => TranslateAsync(() => scope.ReadCodexAsync(chapterId, sceneId, offset, limit, cancellationToken));
}
