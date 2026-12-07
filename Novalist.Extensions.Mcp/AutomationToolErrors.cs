using ModelContextProtocol;
using Novalist.Sdk.Automation;

namespace Novalist.Extensions.Mcp;

internal static class AutomationToolErrors
{
    internal static async Task<T> TranslateAsync<T>(Func<Task<T>> action)
    {
        try { return await action().ConfigureAwait(false); }
        catch (AutomationException error) { throw new McpException(error.Message); }
    }
}
