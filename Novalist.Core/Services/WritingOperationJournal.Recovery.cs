using System.Text.Json;

namespace Novalist.Core.Services;

public sealed partial class WritingOperationJournal
{
    internal Task RecoverForBackupLockedAsync(CancellationToken ct) => RecoverLockedAsync(true, ct);

    // Both legacy records and new pending transactions live directly in this folder.
    // Receipts and retained undo live in subdirectories and never enter the recovery scan.
    private async Task RecoverLockedAsync(bool capturingBackup, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!await _files.DirectoryExistsAsync(CheckedPath(_directory))) return;
        var deferred = new List<string>();
        InvalidDataException? invalid = null;
        foreach (var path in await _files.GetFilesAsync(_directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (Path.GetDirectoryName(path) != _directory || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var operation = await ReadAsync(CheckedPath(path));
                if (operation.State == "prepared" || operation.Structure is not null && operation.State == "committed") deferred.Add(path);
                else await MigrateCompletedAsync(operation);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                invalid ??= new InvalidDataException($"Unable to recover writing transaction at {path}.", ex);
            }
            catch (IOException ex)
            {
                throw new IOException($"Unable to recover writing transaction at {path}. {ex.Message}", ex);
            }
        }
        if (invalid is not null) throw invalid;
        // Rollback needs room for a scene image. Some mobile providers also copy
        // structural inverses during a move. Reclaim completed legacy prose first.
        foreach (var path in deferred)
        {
            ct.ThrowIfCancellationRequested();
            var operation = await ReadAsync(CheckedPath(path));
            try
            {
                if (operation.State == "prepared") await RecoverPreparedAsync(operation, capturingBackup);
                else await MigrateCompletedAsync(operation);
            }
            catch (IOException ex) { throw new IOException($"Unable to recover writing transaction at {path}. {ex.Message}", ex); }
        }
    }

    private async Task MigrateCompletedAsync(WritingOperation operation)
    {
        if (operation.State == "committed")
        {
            // Version 3.8.1 stored the commit decision alongside the full file images.
            await WriteReceiptAsync(operation);
            await FinishCommittedAsync(operation);
            return;
        }
        await WriteRollbackReceiptAsync(operation);
        await _files.DeleteFileAsync(JournalPath(operation.OperationId));
    }

    private async Task RecoverPreparedAsync(WritingOperation operation, bool capturingBackup)
    {
        if ((await ReadReceiptAsync(operation.TransactionId, operation.Fingerprint))?.State == "committed")
        {
            await FinishCommittedAsync(operation);
            return;
        }
        if (capturingBackup && await AllBeforeImagesMatchAsync(operation)) return;
        await RollbackPreparedAsync(operation);
    }

    private async Task<bool> AllBeforeImagesMatchAsync(WritingOperation operation)
    {
        foreach (var change in operation.Files)
            if (await ReadOptionalAsync(Resolve(change.Path)) != change.Before) return false;
        return true;
    }

    private async Task FinishCommittedAsync(WritingOperation operation)
    {
        var path = JournalPath(operation.OperationId);
        if (operation.Structure is null)
        {
            await _files.DeleteFileAsync(path);
            return;
        }
        // The pending record already contains the inverse. Moving it after the receipt
        // is durable avoids needing room for a second copy, including during upgrade.
        var target = StructurePath(operation.OperationId);
        await WriteStructureOwnerAsync(operation);
        await _files.CreateDirectoryAsync(Path.Combine(_directory, "structure"));
        if (!await _files.ExistsAsync(target))
            await _files.MoveFileAsync(path, target);
        else
        {
            if (await _files.ReadTextAsync(target) != await _files.ReadTextAsync(path))
                throw new InvalidDataException($"Conflicting structural undo record: {target}");
            await _files.DeleteFileAsync(path);
        }
    }
}
