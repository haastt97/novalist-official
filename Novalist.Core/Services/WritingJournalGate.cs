using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Novalist.Core.Services;

internal static class WritingJournalGate
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    internal static async Task<IDisposable> EnterAsync(string projectRoot, IFileService files, CancellationToken ct = default)
    {
        var physical = files.UsesPhysicalPaths && !OperatingSystem.IsAndroid() && !OperatingSystem.IsIOS();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        if (physical) root = ResolveLinkedDirectories(new DirectoryInfo(root));
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) root = root.ToUpperInvariant();
        var gate = Gates.GetOrAdd(root, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var handle = physical ? await OpenLockFileAsync(root, ct).ConfigureAwait(false) : null;
            return new Lease(gate, handle);
        }
        catch
        {
            gate.Release();
            throw;
        }
    }

    private static string ResolveLinkedDirectories(DirectoryInfo directory)
    {
        if (directory.LinkTarget is not null && directory.ResolveLinkTarget(returnFinalTarget: true) is DirectoryInfo target)
            directory = target;
        return directory.Parent is { } parent ? Path.Combine(ResolveLinkedDirectories(parent), directory.Name) : directory.FullName;
    }

    private static async Task<IDisposable> OpenLockFileAsync(string root, CancellationToken ct)
    {
        var storage = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        if (string.IsNullOrEmpty(storage)) throw new IOException("The local application data folder is unavailable.");
        var directory = Directory.CreateDirectory(Path.Combine(storage, "Novalist", "WritingLocks"));
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)));
        var path = Path.Combine(directory.FullName, name + ".lock");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Keep one stable file per project so queued processes always contend for the same inode.
                return File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
            }
        }
    }

    // Windows reports ERROR_SHARING_VIOLATION, Unix reports EWOULDBLOCK as the raw errno.
    private static bool IsSharingViolation(IOException error) => OperatingSystem.IsWindows()
        ? error.HResult == unchecked((int)0x80070020)
        : error.HResult == (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 35 : 11);

    private sealed class Lease(SemaphoreSlim gate, IDisposable? handle) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose()
        {
            var held = Interlocked.Exchange(ref _gate, null);
            if (held is null) return;
            try { handle?.Dispose(); }
            finally { held.Release(); }
        }
    }
}
