using System.ComponentModel;
using System.Collections.Concurrent;
using System.Diagnostics;
using Novalist.Core.Models;
using Novalist.Core.Services;

namespace Novalist.Backend;

public sealed partial class Workspace
{
    private readonly ConcurrentDictionary<string, byte> _writingProjectRoots = new(StringComparer.Ordinal);
    internal WritingHistoryOwner? WritingDesktop { get; set; }
    internal Task WritingHistoryCleanup { get; private set; } = Task.CompletedTask;

    private static WritingHistoryOwner? ReadWritingDesktop(string? settingsDirectory)
    {
        if (settingsDirectory is null || !int.TryParse(Environment.GetEnvironmentVariable("NOVALIST_DESKTOP_PID"), out var pid))
            return null;
        try
        {
            using var desktop = Process.GetProcessById(pid);
            var profile = WritingOperationJournal.OperationId(Environment.MachineName + "\n" + Path.GetFullPath(settingsDirectory));
            return new(profile, pid, desktop.StartTime.ToUniversalTime().Ticks, "0");
        }
        catch (Exception error) when (error is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    internal WritingHistoryOwner? CurrentWritingWindow => WritingDesktop is { } desktop &&
        WorkspaceRequestContext.Identity is { Owner: not "0" } identity ? desktop with { Window = identity.Owner } : null;

    internal Task<StructureCommit> ExecuteLocalWritingStructureAsync(StructureRequest request)
    {
        var root = Projects.ProjectRoot ?? throw new InvalidOperationException("No project open.");
        _writingProjectRoots.TryAdd(root, 0);
        return new ManuscriptStructureService(Projects).ExecuteAsync(request, owner: CurrentWritingWindow);
    }

    internal Task ReleaseWritingStructureAsync(string projectPath, string transactionId)
        => _writingProjectRoots.ContainsKey(projectPath)
            ? new WritingOperationJournal(projectPath, FileService).ReleaseStructureAsync(WritingOperationJournal.OperationId(transactionId), CurrentWritingWindow)
            : Task.CompletedTask;

    private static async Task SweepWritingHistoryAsync(WritingOperationJournal journal, WritingHistoryOwner owner, bool windowClosed)
    {
        try { await journal.ReleaseAbandonedStructuresAsync(owner, windowClosed); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            Trace.TraceWarning("Deferred structural history cleanup: {0}", error.GetType().Name);
        }
    }

    internal Task ReleaseClosedWritingWindowAsync(string window)
        => WritingDesktop is { } desktop && Projects.ProjectRoot is { } root
            ? SweepWritingHistoryAsync(new WritingOperationJournal(root, FileService), desktop with { Window = window }, true)
            : Task.CompletedTask;
}
