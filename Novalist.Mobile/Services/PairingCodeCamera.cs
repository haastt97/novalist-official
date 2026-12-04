using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Media;
using Microsoft.Maui.Storage;

namespace Novalist.Mobile.Services;

internal static class PairingCodeCamera
{
    private const int MaximumPhotoBytes = 1024 * 1024;

    internal static async Task<string?> CaptureAsync(CancellationToken ct)
    {
        var picker = MediaPicker.Default;
        if (!picker.IsCaptureSupported)
            throw new InvalidOperationException("This device does not offer a camera.");

        var photo = await MainThread.InvokeOnMainThreadAsync(() => picker.CapturePhotoAsync(new()
        {
            MaximumWidth = 1280,
            MaximumHeight = 1280,
            CompressionQuality = 85,
            RotateImage = true,
            PreserveMetaData = false,
        })).ConfigureAwait(false);
        if (photo is null) return null;

        try
        {
            await using var stream = await photo.OpenReadAsync().ConfigureAwait(false);
            var data = new byte[MaximumPhotoBytes + 1];
            var length = await stream.ReadAtLeastAsync(data, data.Length, throwOnEndOfStream: false, cancellationToken: ct)
                .ConfigureAwait(false);
            if (length > MaximumPhotoBytes)
                throw new InvalidDataException("The camera image was too large to scan.");

            var mime = photo.ContentType is "image/png" or "image/webp" or "image/heic" or "image/heif"
                ? photo.ContentType
                : "image/jpeg";
            return $"data:{mime};base64,{Convert.ToBase64String(data, 0, length)}";
        }
        finally
        {
            DeletePrivateCapture(photo.FullPath);
        }
    }

    private static void DeletePrivateCapture(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return;
        var relative = Path.GetRelativePath(FileSystem.CacheDirectory, path);
        if (relative is "." or ".." || Path.IsPathRooted(relative) ||
            relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) return;
        File.Delete(path);
    }
}
