#if NOVALIST_IMPORT_API
using Microsoft.Extensions.Hosting;

namespace Novalist.Backend;

// The backend owns this listener. Starting or stopping it must leave the desktop process alone.
internal sealed class EmbeddedWebHostLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
#endif
