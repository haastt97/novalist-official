using System.Security.Cryptography;
using Foundation;
using Microsoft.Maui.ApplicationModel;
using Novalist.Core.Services;

namespace Novalist.Mobile.Services;

/// <summary>Finds the Documents directory that Apple exposes as Novalist in iCloud Drive.</summary>
internal static partial class ICloudDriveFolder
{
    private const string ContainerId = "iCloud.com.novalist.fork";

    internal sealed record Location(string Path, string AccountId);

    internal static async Task<Location> ResolveAsync(CancellationToken ct, string? expectedAccount = null)
    {
        using var identity = await MainThread.InvokeOnMainThreadAsync(GetIdentity);
        var path = await Task.Run(() =>
        {
            using var container = NSFileManager.DefaultManager.GetUrlForUbiquityContainer(ContainerId);
            if (container?.Path is not { Length: > 0 } root)
                throw new InvalidOperationException(
                    "Novalist could not open its iCloud Drive folder. Check iCloud Drive in Settings and use a build signed for Novalist’s iCloud container.");
            return Path.Combine(root, "Documents");
        }, ct).ConfigureAwait(false);

        // A system account can change while resolving the container. Do not
        // direct an existing sync link to a different account's directory.
        using var latestIdentity = await MainThread.InvokeOnMainThreadAsync(GetIdentity);
        if (!identity.Equals(latestIdentity))
            throw new InvalidOperationException("The iCloud account changed. Retry after iCloud Drive has finished signing in.");
        using var archive = NSKeyedArchiver.GetArchivedData(identity, requiresSecureCoding: false, out _)
            ?? throw new InvalidOperationException("Novalist could not verify the iCloud account on this device.");
        var identityBytes = archive.ToArray();
        try
        {
            var accountId = Convert.ToHexStringLower(SHA256.HashData(identityBytes));
            if (expectedAccount is not null && expectedAccount != accountId)
                throw new InvalidOperationException("Sign in to the Apple Account used to set up this sync.");
            ct.ThrowIfCancellationRequested();
            await new CoordinatedFileService(new IosFileAccessCoordinator()).CreateDirectoryAsync(path).ConfigureAwait(false);
            using var currentIdentity = await MainThread.InvokeOnMainThreadAsync(GetIdentity).ConfigureAwait(false);
            if (!identity.Equals(currentIdentity))
                throw new InvalidOperationException("The iCloud account changed. Retry after iCloud Drive has finished signing in.");
            ct.ThrowIfCancellationRequested();
            return new(path, accountId);
        }
        finally { CryptographicOperations.ZeroMemory(identityBytes); }
    }

    private static NSObject GetIdentity() => NSFileManager.DefaultManager.UbiquityIdentityToken
        ?? throw new InvalidOperationException("Sign in to your Apple Account and turn on iCloud Drive in Settings.");
}
