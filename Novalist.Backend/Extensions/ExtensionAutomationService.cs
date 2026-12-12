#if NOVALIST_IMPORT_API
using Novalist.Sdk.Automation;

namespace Novalist.Backend.Extensions;

internal sealed class ExtensionAutomationService(Workspace workspace, SemaphoreSlim workspaceGate)
    : IExtensionAutomationService, IDisposable
{
    private readonly Lock _gate = new();
    private readonly HashSet<AutomationSession> _sessions = [];
    private bool _disposed;
    private bool _wasAvailable;

    internal Rpc.ManuscriptProposalsRpc Proposals { get; } = new(workspace, workspaceGate);

    public bool CanOpenSession => workspace.Projects.ActiveDraftRoot != null;
    public event Action? AvailabilityChanged;

    public IAutomationSession OpenSession()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!CanOpenSession) throw new AutomationException("Open a book draft before sharing.");
            var session = new AutomationSession(workspace, workspaceGate, Remove, Proposals);
            _sessions.Add(session);
            return session;
        }
    }

    public void RevokeChangedScopes()
    {
        Proposals.DiscardIfScopeChanged();
        AutomationSession[] stale;
        bool availabilityChanged;
        lock (_gate)
        {
            stale = _sessions.Where(session => !session.Matches).ToArray();
            var available = CanOpenSession;
            availabilityChanged = _wasAvailable != available;
            _wasAvailable = available;
        }
        foreach (var session in stale) session.Stop();
        if (availabilityChanged && AvailabilityChanged is { } changed)
        {
            foreach (Action notify in changed.GetInvocationList())
            {
                try { notify(); }
                catch (Exception error) { Log.Error($"Extension automation callback failed: {error.Message}"); }
            }
        }
    }

    private void Remove(AutomationSession session)
    {
        lock (_gate) _sessions.Remove(session);
    }

    public void Dispose()
    {
        AutomationSession[] active;
        lock (_gate)
        {
            _disposed = true;
            active = _sessions.ToArray();
            _sessions.Clear();
        }
        foreach (var session in active) session.Stop();
        Proposals.Clear();
    }
}
#endif
