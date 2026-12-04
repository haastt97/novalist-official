using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Novalist.Core.Models;

namespace Novalist.Core.Services;

public sealed partial class WritingOperationJournal
{
    private sealed record TransactionReceipt(string TransactionId, string Fingerprint, WritingSceneHash[] Hashes,
        SceneRef? FocusScene, WritingStructureContext? Structure,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RolledBack = false);

    private readonly record struct ReceiptKey(string FileName, long Sequence);

    private static ReceiptKey KeyForReceipt(string transactionId)
    {
        var parts = transactionId.Split(':', 4);
        if (parts.Length == 3)
        {
            var sharedMetadata = parts[0] == "shared-metadata";
            var owner = sharedMetadata ? parts[2] : parts[1];
            var number = sharedMetadata ? parts[1] : parts[2];
            var ordered = parts[0] switch
            {
                "structure-history" => owner.Length == 64 && owner.All(char.IsAsciiHexDigit),
                "shared-metadata" or "writing-v1" => Guid.TryParseExact(owner, "D", out _),
                _ => false
            };
            if (ordered && long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
                return new($"stream-{OperationId(parts[0] + ":" + owner)}.json", sequence);
        }
        return new($"single-{OperationId(transactionId)}.json", 0);
    }

    private async Task<TransactionReceipt?> ReadStoredReceiptAsync(ReceiptKey key)
    {
        var path = CheckedPath(Path.Combine(_directory, "receipts", key.FileName));
        if (!await _files.ExistsAsync(path)) return null;
        var receipt = JsonSerializer.Deserialize<TransactionReceipt>(await _files.ReadTextAsync(path));
        if (receipt?.TransactionId is null || receipt.Fingerprint is null || receipt.Hashes is null
            || KeyForReceipt(receipt.TransactionId).FileName != key.FileName)
            throw new InvalidDataException($"Invalid writing transaction receipt: {path}");
        return receipt;
    }

    private static void VerifyReceipt(TransactionReceipt receipt, string transactionId, string fingerprint)
    {
        if (receipt.TransactionId != transactionId || receipt.Fingerprint != fingerprint)
            throw new InvalidOperationException("The transaction identifier was already used for different edits.");
    }

    private async Task<WritingOperation?> ReadReceiptAsync(string transactionId, string fingerprint)
    {
        var key = KeyForReceipt(transactionId);
        var receipt = await ReadStoredReceiptAsync(key);
        if (receipt is null) return null;
        var retained = KeyForReceipt(receipt.TransactionId).Sequence;
        if (key.Sequence > retained) return null;
        if (key.Sequence < retained)
            throw new InvalidOperationException("A newer writing transaction already acknowledged this stream.");
        VerifyReceipt(receipt, transactionId, fingerprint);
        return new(OperationId(transactionId), transactionId, fingerprint, receipt.RolledBack ? "rolledBack" : "committed", [])
            { Hashes = receipt.Hashes, FocusScene = receipt.FocusScene, Structure = receipt.Structure };
    }

    private Task WriteReceiptAsync(WritingOperation operation) => SaveReceiptAsync(operation, rolledBack: false);

    private Task WriteRollbackReceiptAsync(WritingOperation operation) => SaveReceiptAsync(operation, rolledBack: true);

    private async Task SaveReceiptAsync(WritingOperation operation, bool rolledBack)
    {
        var key = KeyForReceipt(operation.TransactionId);
        var prior = await ReadStoredReceiptAsync(key);
        if (prior is not null)
        {
            var retained = KeyForReceipt(prior.TransactionId).Sequence;
            if (retained > key.Sequence) return;
            if (retained == key.Sequence)
            {
                VerifyReceipt(prior, operation.TransactionId, operation.Fingerprint);
                if (!prior.RolledBack || rolledBack) return;
            }
        }
        var receipt = rolledBack
            ? new TransactionReceipt(operation.TransactionId, operation.Fingerprint, [], null, null, true)
            : new TransactionReceipt(operation.TransactionId, operation.Fingerprint, operation.Hashes, operation.FocusScene, operation.Structure);
        var directory = CheckedPath(Path.Combine(_directory, "receipts"));
        await _files.CreateDirectoryAsync(directory);
        await _files.WriteTextAsync(CheckedPath(Path.Combine(directory, key.FileName)), JsonSerializer.Serialize(receipt));
    }

    private Task ReleaseStructureHistoryReceiptAsync(string operationId)
    {
        var key = KeyForReceipt($"structure-history:{operationId}:1");
        return _files.DeleteFileAsync(CheckedPath(Path.Combine(_directory, "receipts", key.FileName)));
    }
}
