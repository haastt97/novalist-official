#if NOVALIST_IMPORT_API
using Novalist.Sdk.Automation;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Utilities;

namespace Novalist.Backend.Extensions;

internal sealed partial class AutomationSession : IAutomationSession
{
    private readonly Workspace _workspace;
    private readonly SemaphoreSlim _workspaceGate;
    private readonly object _openSession;
    private readonly string _projectRoot;
    private readonly string _readProjectRoot;
    private readonly string _readDraftRoot;
    private readonly string _bookId;
    private readonly string _draftId;
    private readonly string _draftRoot;
    private readonly SceneDocumentReader _reader;
    private readonly EntityService _entities;
    private readonly CancellationTokenSource _stop = new();
    private enum SceneAccess { Read, Propose, Write }
    private volatile SceneAccess _sceneAccess;
    private readonly Action<AutomationSession>? _onDispose;
    private readonly Rpc.ManuscriptProposalsRpc? _proposals;
    private int _disposed;

    public AutomationSession(Workspace workspace, SemaphoreSlim workspaceGate, Action<AutomationSession>? onDispose = null,
        Rpc.ManuscriptProposalsRpc? proposals = null)
    {
        _workspace = workspace;
        _workspaceGate = workspaceGate;
        _onDispose = onDispose;
        _proposals = proposals;
        var projects = workspace.Projects;
        _openSession = projects.OpenSession;
        _projectRoot = projects.ProjectRoot ?? throw new InvalidOperationException("Open a project first.");
        var book = projects.ActiveBook ?? throw new InvalidOperationException("Open a book first.");
        var draft = book.ActiveDraft ?? throw new InvalidOperationException("Open a draft first.");
        _bookId = book.Id;
        _draftId = draft.Id;
        _draftRoot = projects.ActiveDraftRoot ?? throw new InvalidOperationException("Open a draft first.");
        // Follow an explicitly opened project alias, but keep the draft and its
        // ancestors under that project tied to their own storage locations.
        _readProjectRoot = new DirectoryInfo(_projectRoot).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? _projectRoot;
        _readDraftRoot = Path.Combine(_readProjectRoot, Path.GetRelativePath(_projectRoot, _draftRoot));
        _reader = new(projects, workspace.FileService);
        _entities = new(projects, ResolveCodexReadPath);
        Stopped = _stop.Token;
    }

    public CancellationToken Stopped { get; }
    public bool WriteEnabled
    {
        get => _sceneAccess == SceneAccess.Write;
        set => _sceneAccess = value ? SceneAccess.Write : SceneAccess.Read;
    }
    public bool ProposalsEnabled
    {
        get => _sceneAccess == SceneAccess.Propose;
        set => _sceneAccess = value ? SceneAccess.Propose : SceneAccess.Read;
    }
    public string BookName => _workspace.Projects.ActiveBook!.Name;
    public string DraftName => _workspace.Projects.ActiveBook!.ActiveDraft!.Name;

    public bool Matches => !Stopped.IsCancellationRequested
        && ReferenceEquals(_openSession, _workspace.Projects.OpenSession)
        && _projectRoot == _workspace.Projects.ProjectRoot
        && _bookId == _workspace.Projects.ActiveBook?.Id
        && _draftId == _workspace.Projects.ActiveBook?.ActiveDraftId
        && _draftRoot == _workspace.Projects.ActiveDraftRoot;

    public void Stop()
    {
        try { _stop.Cancel(); }
        catch (ObjectDisposedException) { /* The extension already released the lease. */ }
        catch (AggregateException error) { Log.Error($"Extension automation cancellation failed: {error.Message}"); }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
        _onDispose?.Invoke(this);
        _stop.Dispose();
    }

    public Task<BookInfo> GetBookAsync(CancellationToken ct) => RunAsync(
        _ => Task.FromResult(new BookInfo(_bookId, BookName, _draftId, DraftName)), ct);

    public Task<ItemPage<ChapterInfo>> ListChaptersAsync(int offset, int limit, CancellationToken ct) => RunAsync(
        _ => Task.FromResult(Page(_workspace.Projects.GetChaptersOrdered()
            .Where(chapter => chapter.DeletedAt == null)
            .Select(chapter => new ChapterInfo(chapter.Guid, chapter.Title)), offset, limit)), ct);

    public Task<ItemPage<SceneInfo>> ListScenesAsync(string chapterId, int offset, int limit, CancellationToken ct) => RunAsync(
        _ => Task.FromResult(Page(SharedScenes(chapterId).Select(scene => new SceneInfo(scene.Id, scene.Title)),
            offset, limit)), ct);

    public Task<TextPage> ReadSceneAsync(string chapterId, string sceneId, int offset, int limit, CancellationToken ct) => RunAsync(
        async token =>
        {
            var (_, snapshot) = await ReadSceneDocumentAsync(chapterId, sceneId, token);
            return Slice(SceneSearchText(TrackedChanges.Final(snapshot.Html)).Text.Trim('\n'), offset, limit)
                with { SceneRevision = snapshot.Hash };
        }, ct);

    public Task<TextPage> ReadCodexAsync(string chapterId, string sceneId, int offset, int limit, CancellationToken ct) => RunAsync(
        async token =>
        {
            var (_, snapshot) = await ReadSceneDocumentAsync(chapterId, sceneId, token);
            var prose = PlainProse(snapshot.Html);
            // Use the same scene-scoped entries and section exclusions as AI Assistant.
            var entries = await Extensions.HostServices.GetAiContextForProseAsync(_entities, prose);
            return Slice(string.Join("\n\n", entries.Select(entry =>
                string.Join("\n\n", new[] { $"## {entry.Name} ({entry.TypeKey})" }.Concat(
                    entry.Sections.Select(section => $"### {section.Title}\n{section.Content}"))))), offset, limit);
        }, ct);

    private IEnumerable<SceneData> SharedScenes(string chapterId)
    {
        if (!_workspace.Projects.GetChaptersOrdered().Any(chapter => chapter.Guid == chapterId && chapter.DeletedAt == null))
            throw new AutomationException("Chapter unavailable. Use list_chapters for the current draft.");

        return _workspace.Projects.GetScenesForChapter(chapterId)
            .Where(scene => !scene.Inactive && !scene.ExcludeFromExport && scene.ArchivedAt == null);
    }

    private static string PlainProse(string html) => TextDiff.StripBlockHtml(html).Trim('\n');

    private async Task<(ResolvedWritingScene Document, WritingSceneSnapshot Snapshot)> ReadSceneDocumentAsync(
        string chapterId, string sceneId, CancellationToken ct)
    {
        if (!SharedScenes(chapterId).Any(scene => scene.Id == sceneId))
            throw new AutomationException("Scene unavailable. Use list_scenes for the current chapter.");

        var scene = await _reader.ResolveAsync(new(_bookId, _draftId, chapterId, sceneId), ct);
        var path = Path.Combine(_readDraftRoot, Path.GetRelativePath(_draftRoot, scene.Path));
        if (!IsUnlinkedPath(_readDraftRoot, _readProjectRoot) || !IsUnlinkedPath(path, _readDraftRoot))
            throw new AutomationException("The scene file is linked or outside the shared draft.");

        try
        {
            return (scene, await _reader.ReadResolvedAsync(scene with { Path = path }, ct, requireSaved: true));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new AutomationException("The saved scene could not be read. Open it in Novalist and retry.");
        }
    }

    private string? ResolveCodexReadPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (IsUnlinkedPath(fullPath, _readProjectRoot)) return fullPath;
        var resolved = Path.GetFullPath(Path.GetRelativePath(_projectRoot, fullPath), _readProjectRoot);
        return IsUnlinkedPath(resolved, _readProjectRoot) ? resolved : null;
    }

    private static bool IsUnlinkedPath(string path, string root) => FolderImportService.IsSafeContainedPath(path, root,
        static candidate => new FileInfo(candidate).LinkTarget is null ? null : string.Empty);

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, Stopped);
        await _workspaceGate.WaitAsync(linked.Token);
        var lease = new WorkspaceGateLease(_workspaceGate);
        using var context = WorkspaceRequestContext.Enter(null, lease);
        try
        {
            if (!Matches)
                throw new AutomationException("The open draft changed. Start a new MCP connection in Novalist.");
            var result = await read(linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            lease.Active = false;
            lease.Yield();
        }
    }

    private static ItemPage<T> Page<T>(IEnumerable<T> source, int offset, int limit)
    {
        ValidatePage(offset, limit, 100);
        var items = source.Skip(offset).Take(limit + 1).ToArray();
        return items.Length > limit ? new(items[..limit], offset + limit) : new(items, null);
    }

    private static TextPage Slice(string text, int offset, int limit)
    {
        ValidatePage(offset, limit, 4000);
        if (offset > text.Length || (offset < text.Length && char.IsLowSurrogate(text[offset])))
            throw new AutomationException("Start at offset 0 or use the previous page's nextOffset.");
        var end = offset + Math.Min(limit, text.Length - offset);
        if (end < text.Length && char.IsLowSurrogate(text[end]))
            end += end == offset + 1 ? 1 : -1;
        return new(text[offset..end], end < text.Length ? end : null, ContentHasher.Hash(text));
    }

    private static void ValidatePage(int offset, int limit, int maximum)
    {
        if (offset < 0 || limit < 1 || limit > maximum)
            throw new AutomationException($"Use a nonnegative offset and a limit from 1 to {maximum}.");
    }
}

#endif
