using Microsoft.Maui.Storage;
using Novalist.Core.Services;

namespace Novalist.Mobile.Services;

public sealed class IosProjectAccess : MobileProjectAccess
{
    private static readonly object ActiveOwnerGate = new();
    private static IosProjectAccess? _activeOwner;
    private readonly IosFileAccessCoordinator _coordinator;
    private readonly IosStoredPathResolver _paths = new();
    public override IFileService Files { get; }
    public override IArchiveService Archives { get; }
    public override string DefaultRoot => AppFolders.Documents;

    public IosProjectAccess()
    {
        _coordinator = new IosFileAccessCoordinator();
        Files = new CoordinatedFileService(_coordinator);
        Archives = new CoordinatedArchiveService(Files, FileSystem.Current.CacheDirectory);
    }

    public override string? Resolve(string storedPath) => _paths.Resolve(storedPath);
    public override bool BeginAccess(string path) => SecurityScopedFolders.BeginAccess(path);
    public override void Release(string path) => _paths.Release(path);
    public override Task<string?> PickFolderAsync() => SecurityScopedFolders.PickFolderAsync();

    public override Task<string> ReadAssetAsync(string path, string mimeType)
        => _coordinator.ReadAsync(path, file => MobileAssetReader.ReadDataUri(file, mimeType));

    public override async Task SetActiveAsync(string? path)
    {
        lock (ActiveOwnerGate)
        {
            _activeOwner = this;
            IosStoredPathResolver.ActiveProjectPath = path;
        }
        SecurityScopedFolders.ReleaseExcept(path);
        if (!string.IsNullOrEmpty(path))
            await IosStoredPathResolver.OwnedPaths.RecordAsync(path).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        bool shouldRelease;
        lock (ActiveOwnerGate)
        {
            shouldRelease = ReferenceEquals(_activeOwner, this);
            if (shouldRelease)
            {
                _activeOwner = null;
                IosStoredPathResolver.ActiveProjectPath = null;
            }
        }
        if (shouldRelease)
            SecurityScopedFolders.ReleaseExcept(null);
    }
}
