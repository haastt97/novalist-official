using System.Text.Json;
using Novalist.Core.Services;
using StreamJsonRpc;

namespace Novalist.Backend.Rpc;

public sealed partial class WritingRpc
{
    public sealed record TransactionRange(Guid Owner, long First, long Last);

    [JsonRpcMethod("writing/reserveTransactionIds")]
    public async Task<TransactionRange> ReserveTransactionIdsAsync(int windowSlot, string kind, int streamSlot)
    {
        if (windowSlot < 0 || streamSlot < 0 || kind is not ("document" or "structure" or "search"))
            throw new InvalidDataException("Invalid writing transaction stream.");
        var settings = workspace.SettingsDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Novalist");
        var directory = Path.Combine(settings, "writing-streams");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{windowSlot}-{kind}-{streamSlot}.json");
        var files = new FileService();
        using var lease = await WritingJournalGate.EnterAsync(directory, files);
        var owner = Guid.NewGuid();
        long first = 1;
        if (await files.ExistsAsync(path))
        {
            var previous = JsonSerializer.Deserialize<TransactionRange>(await files.ReadTextAsync(path));
            if (previous is null || previous.Owner == Guid.Empty || previous.First < 1 || previous.Last < previous.First)
                throw new InvalidDataException("Invalid writing transaction sequence reservation.");
            owner = previous.Owner;
            first = checked(previous.Last + 1);
        }
        var range = new TransactionRange(owner, first, checked(first + 65_535));
        if (range.Last > 9_007_199_254_740_991L) throw new InvalidDataException("Writing transaction sequence exhausted.");
        await files.WriteTextAsync(path, JsonSerializer.Serialize(range));
        return range;
    }
}
