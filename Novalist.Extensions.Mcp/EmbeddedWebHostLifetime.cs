using Microsoft.Extensions.Hosting;

namespace Novalist.Extensions.Mcp;

// The listener can stop independently of the Novalist desktop process.
internal sealed class EmbeddedWebHostLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
