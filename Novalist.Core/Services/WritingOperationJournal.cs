using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Novalist.Core.Models;

namespace Novalist.Core.Services;

public sealed partial class WritingOperationJournal
{
    private readonly string _root;
    private readonly string _directory;
    private readonly IFileService _files;

    public WritingOperationJournal(string projectRoot, IFileService files)
    {
        _root = Path.GetFullPath(projectRoot);
        _directory = StorageDirectory(_root);
        _files = files;
    }

    internal static string StorageDirectory(string root) => Path.Combine(root, ".novalist", "writing-operations");

    public async Task<WritingOperation?> FindAsync(string transactionId, string fingerprint)
    {
        using var lease = await WritingJournalGate.EnterAsync(_root, _files);
        return await FindLockedAsync(transactionId, fingerprint);
    }

    private async Task<WritingOperation?> FindLockedAsync(string transactionId, string fingerprint)
    {
        var receipt = await ReadReceiptAsync(transactionId, fingerprint);
        if (receipt?.State == "committed") return receipt;
        var id = OperationId(transactionId);
        var path = JournalPath(id);
        if (!await _files.ExistsAsync(path)) return receipt;
        var operation = await ReadAsync(path);
        if (operation.TransactionId != transactionId || operation.Fingerprint != fingerprint)
            throw new InvalidOperationException("The transaction identifier was already used for different edits.");
        return operation;
    }

    public async Task<WritingOperation> ReadOperationAsync(string operationId)
    {
        using var lease = await WritingJournalGate.EnterAsync(_root, _files);
        var operation = await ReadAsync(StructurePath(operationId));
        if (operation.Structure is null) throw new InvalidDataException("Invalid structural undo record.");
        return operation with { State = "committed" };
    }

    public async Task<WritingOperation> PrepareAndCommitAsync(string transactionId, string fingerprint,
        IReadOnlyList<WritingFileMutation> mutations, CancellationToken ct = default, WritingSceneHash[]? hashes = null,
        WritingStructureDetails? structure = null)
    {
        using var lease = await WritingJournalGate.EnterAsync(_root, _files, ct);
        await RecoverLockedAsync(false, ct);
        var operation = await PrepareLockedAsync(transactionId, fingerprint, mutations, ct, hashes, structure);
        if (operation.State != "committed") await CommitLockedAsync(operation, ct);
        return operation with { State = "committed", Files = [] };
    }

    public async Task<WritingOperation> PrepareAsync(string transactionId, string fingerprint,
        IReadOnlyList<WritingFileMutation> mutations, CancellationToken ct = default, WritingSceneHash[]? hashes = null,
        WritingStructureDetails? structure = null)
    {
        using var lease = await WritingJournalGate.EnterAsync(_root, _files, ct);
        return await PrepareLockedAsync(transactionId, fingerprint, mutations, ct, hashes, structure);
    }

    private async Task<WritingOperation> PrepareLockedAsync(string transactionId, string fingerprint,
        IReadOnlyList<WritingFileMutation> mutations, CancellationToken ct, WritingSceneHash[]? hashes,
        WritingStructureDetails? structure)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);
        var changes = mutations.Select(mutation => mutation with { Path = RelativePath(mutation.Path) }).ToArray();
        if (changes.Length == 0 || changes.Select(change => change.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != changes.Length)
            throw new InvalidDataException("A writing operation requires distinct affected files.");
        var existing = await FindLockedAsync(transactionId, fingerprint);
        if (existing?.State == "committed") return existing;
        if (existing?.State == "prepared") await RollbackPreparedAsync(existing);
        await ValidateBeforeAsync(changes, ct);
        var operation = new WritingOperation(OperationId(transactionId), transactionId, fingerprint, "prepared", changes) { Hashes = hashes ?? [], FocusScene = structure?.FocusScene, Structure = structure?.Context };
        await _files.CreateDirectoryAsync(_directory);
        await SaveAsync(operation);
        return operation;
    }

    public async Task CommitAsync(WritingOperation operation, CancellationToken ct = default)
    {
        using var lease = await WritingJournalGate.EnterAsync(_root, _files, ct);
        ValidateIdentity(operation);
        var stored = await FindLockedAsync(operation.TransactionId, operation.Fingerprint);
        if (stored?.State == "committed")
        {
            var path = JournalPath(stored.OperationId);
            if (await _files.ExistsAsync(path))
            {
                var retained = await ReadAsync(path);
                await WriteReceiptAsync(retained);
                await FinishCommittedAsync(retained);
            }
            return;
        }
        if (stored is null)
            throw new InvalidOperationException("Prepare the operation before committing it.");
        await CommitLockedAsync(stored, ct);
    }

    private async Task CommitLockedAsync(WritingOperation operation, CancellationToken ct)
    {
        if (operation.State != "prepared") throw new InvalidOperationException("Prepare the retained operation before retrying.");
        await ValidateBeforeAsync(operation.Files, ct);
        try
        {
            foreach (var change in operation.Files)
            {
                ct.ThrowIfCancellationRequested();
                var path = Resolve(change.Path);
                if (await ReadOptionalAsync(path) != change.Before)
                    throw new WritingConflictException("A writing file changed during commit.");
                await WriteOptionalAsync(path, change.After);
            }
            await WriteReceiptAsync(operation);
        }
        catch
        {
            // A provider can report failure after publishing the receipt.
            if ((await ReadReceiptAsync(operation.TransactionId, operation.Fingerprint))?.State != "committed")
                await RollbackPreparedAsync(operation);
            throw;
        }
        await FinishCommittedAsync(operation);
    }

    public async Task RollbackAsync(WritingOperation operation)
    {
        using var lease = await WritingJournalGate.EnterAsync(_root, _files);
        ValidateIdentity(operation);
        var stored = await FindLockedAsync(operation.TransactionId, operation.Fingerprint);
        if (stored?.State == "prepared") await RollbackPreparedAsync(stored);
    }

    private static void ValidateIdentity(WritingOperation operation)
    {
        if (operation.OperationId != OperationId(operation.TransactionId))
            throw new InvalidDataException("Invalid writing operation identifier.");
    }

    private async Task RollbackPreparedAsync(WritingOperation operation)
    {
        var conflicted = false;
        foreach (var change in operation.Files.Reverse())
        {
            var path = Resolve(change.Path);
            var current = await ReadOptionalAsync(path);
            if (current == change.Before) continue;
            if (current != change.After)
            {
                conflicted = true;
                continue;
            }
            await WriteOptionalAsync(path, change.Before);
        }
        if (conflicted) throw new IOException("Recovery retained an affected file with newer changes.");
        await WriteRollbackReceiptAsync(operation);
        await _files.DeleteFileAsync(JournalPath(operation.OperationId));
    }

    public async Task RecoverAsync(CancellationToken ct = default)
    {
        using var lease = await WritingJournalGate.EnterAsync(_root, _files, ct);
        await RecoverLockedAsync(false, ct);
    }

    private async Task ValidateBeforeAsync(IEnumerable<WritingFileMutation> changes, CancellationToken ct)
    {
        foreach (var change in changes)
        {
            ct.ThrowIfCancellationRequested();
            if (await ReadOptionalAsync(Resolve(change.Path)) != change.Before)
                throw new WritingConflictException("An affected writing file changed before commit.");
        }
    }

    private async Task<WritingOperation> ReadAsync(string path)
    {
        var operation = JsonSerializer.Deserialize<WritingOperation>(await _files.ReadTextAsync(path));
        if (operation?.TransactionId is null || operation.Fingerprint is null || operation.Hashes is null
            || operation.OperationId != OperationId(operation.TransactionId)
            || Path.GetFileName(path) != operation.OperationId + ".json"
            || operation.State is not ("prepared" or "committed" or "rolledBack")
            || operation.Files is not { Length: > 0 })
            throw new InvalidDataException($"Invalid writing recovery record: {path}");
        foreach (var file in operation.Files)
        {
            if (string.IsNullOrEmpty(file?.Path)) throw new InvalidDataException($"Invalid writing file in {path}");
            _ = Resolve(file.Path);
        }
        return operation;
    }

    private Task SaveAsync(WritingOperation operation)
        => _files.WriteTextAsync(JournalPath(operation.OperationId), JsonSerializer.Serialize(operation));

    public static string OperationId(string transactionId)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(transactionId)));

    private string JournalPath(string id)
    {
        if (id.Length != 64 || id.Any(character => !char.IsAsciiHexDigit(character)))
            throw new InvalidDataException("Invalid writing operation identifier.");
        return CheckedPath(Path.Combine(_directory, id + ".json"));
    }

    private string StructurePath(string id) => CheckedPath(Path.Combine(_directory, "structure", Path.GetFileName(JournalPath(id))));

    private string RelativePath(string path)
    {
        var relative = Path.GetRelativePath(_root, Path.GetFullPath(path));
        _ = Resolve(relative);
        return relative;
    }

    private string Resolve(string relative)
    {
        if (Path.IsPathRooted(relative)) throw new InvalidDataException("Writing recovery paths must be relative.");
        var path = SceneDocumentReader.ResolveProjectPath(_root, relative);
        if (path.StartsWith(_directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A writing operation cannot modify its recovery records.");
        return CheckedPath(path);
    }

    private async Task<string?> ReadOptionalAsync(string path)
        => await _files.ExistsAsync(path) ? await _files.ReadTextAsync(path) : null;

    private Task WriteOptionalAsync(string path, string? content)
        => content is null ? _files.DeleteFileAsync(path) : _files.WriteTextAsync(path, content);
}

public sealed record WritingFileMutation(string Path, string? Before, string? After);
public sealed record WritingStructureDetails(SceneRef? FocusScene, WritingStructureContext Context);
public sealed record WritingOperation(string OperationId, string TransactionId, string Fingerprint, string State, WritingFileMutation[] Files)
{
    public WritingSceneHash[] Hashes { get; init; } = [];
    public SceneRef? FocusScene { get; init; }
    public WritingStructureContext? Structure { get; init; }
}
