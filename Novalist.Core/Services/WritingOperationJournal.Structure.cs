using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Novalist.Core.Models;

namespace Novalist.Core.Services;

public sealed partial class WritingOperationJournal
{
    public Task ReleaseStructureAsync(string operationId, WritingHistoryOwner? requestedBy = null)
        => ReleaseStructureAsync(operationId, requestedBy, requireOwner: false);

    private async Task ReleaseStructureAsync(string operationId, WritingHistoryOwner? requestedBy, bool requireOwner)
    {
        using var lease = await WritingJournalGate.EnterAsync(_root, _files);
        if (await HasPendingJournalAsync())
            throw new IOException("Structural history cleanup is waiting for writing recovery.");
        await DeleteStructureAsync(operationId, requestedBy, requireOwner);
    }

    public Task ReleaseAbandonedStructuresAsync(WritingHistoryOwner desktop, bool windowClosed = false)
        => ReleaseAbandonedStructuresAsync(desktop, windowClosed, ReadProcessStartTicks);

    internal async Task ReleaseAbandonedStructuresAsync(WritingHistoryOwner desktop, bool windowClosed, Func<int, long> readProcessStartTicks)
    {
        var directory = CheckedPath(Path.Combine(_directory, "structure-owners"));
        if (!await _files.DirectoryExistsAsync(directory)) return;
        foreach (var path in await _files.GetFilesAsync(directory, "*.json"))
        {
            if (Path.GetDirectoryName(path) != directory || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            var owner = await ReadStructureOwnerAsync(path);
            if (owner is null || owner.Profile != desktop.Profile) continue;
            if ((windowClosed && owner == desktop) || ProcessHasEnded(owner, readProcessStartTicks))
                await ReleaseStructureAsync(Path.GetFileNameWithoutExtension(path), owner, requireOwner: true);
        }
    }

    private async Task<bool> HasPendingJournalAsync()
        => await _files.DirectoryExistsAsync(CheckedPath(_directory)) &&
            (await _files.GetFilesAsync(_directory, "*.json")).Any(path => Path.GetDirectoryName(path) == _directory);

    private async Task<WritingHistoryOwner?> ReadStructureOwnerAsync(string path)
    {
        try { return JsonSerializer.Deserialize<WritingHistoryOwner>(await _files.ReadTextAsync(CheckedPath(path))); }
        catch (FileNotFoundException) { return null; } // Another window completed the release.
        catch (JsonException)
        {
            Trace.TraceWarning("Invalid structural history owner at {0}. The undo record was retained.", path);
            return null;
        }
    }

    private async Task WriteStructureOwnerAsync(WritingOperation operation)
    {
        if (operation.Structure?.Owner is not { } owner) return;
        var directory = CheckedPath(Path.Combine(_directory, "structure-owners"));
        await _files.CreateDirectoryAsync(directory);
        await _files.WriteTextAsync(CheckedPath(Path.Combine(directory, operation.OperationId + ".json")), JsonSerializer.Serialize(owner));
    }

    private static long ReadProcessStartTicks(int processId)
    {
        using var process = Process.GetProcessById(processId);
        return process.StartTime.ToUniversalTime().Ticks;
    }

    private static bool ProcessHasEnded(WritingHistoryOwner owner, Func<int, long> readProcessStartTicks)
    {
        if (owner.ProcessId <= 0 || owner.StartedUtcTicks <= 0) return false;
        try
        {
            return readProcessStartTicks(owner.ProcessId) != owner.StartedUtcTicks;
        }
        catch (ArgumentException) { return true; } // The OS no longer has this PID.
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false; // Preserve ownership when the OS cannot establish process identity.
        }
    }

    private async Task DeleteStructureAsync(string operationId, WritingHistoryOwner? requestedBy, bool requireOwner)
    {
        var inverse = StructurePath(operationId);
        var ownerPath = CheckedPath(Path.Combine(_directory, "structure-owners", operationId + ".json"));
        if (!await _files.ExistsAsync(inverse))
        {
            if (await _files.ExistsAsync(ownerPath) && await ReadStructureOwnerAsync(ownerPath) is { } recorded && recorded == requestedBy)
                await _files.DeleteFileAsync(ownerPath);
            return;
        }
        var operation = await ReadAsync(inverse);
        if (operation.Structure is not { } context) throw new InvalidDataException($"Invalid structural undo record: {inverse}");
        if ((requireOwner || context.Owner is not null) && context.Owner != requestedBy) return;
        var metadata = Path.Combine(_root, ".novalist");
        var history = CheckedPath(Path.Combine(metadata, "writing-history", operationId + ".json"));
        var marker = CheckedPath(Path.Combine(metadata, "writing-structure", operationId + ".json"));
        await _files.DeleteFileAsync(history);
        await _files.DeleteFileAsync(marker);
        await ReleaseStructureHistoryReceiptAsync(operationId);
        await _files.DeleteFileAsync(inverse);
        await _files.DeleteFileAsync(ownerPath);
    }
}
