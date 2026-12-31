using MMCA.Common.UI.Services.Capabilities.Media;

namespace MMCA.Common.UI.Maui.Capabilities.Media;

/// <summary>
/// MAUI Essentials media picker (ADR-045, avatar upload). MediaPicker owns the platform
/// permission prompts (photo library on pick, camera on capture); a denied permission,
/// cancelled sheet, or unsupported device all surface as <see langword="null"/>, never an
/// exception. A capture is downscaled and recompressed on the device, because a full-size camera
/// capture is several megabytes and an avatar upload is capped well below that.
/// <para>
/// On Android a picked photo is read as its original bytes and re-encoded only when it needs it:
/// larger than the 2 MB avatar cap, or carrying an EXIF rotation. The platform resize
/// re-encoded every pick, which turned a truncated file into a valid half-black JPEG the server then
/// saved; passed through, the server refuses it as undecodable. The other platforms keep the
/// platform resize on pick as well as capture.
/// </para>
/// </summary>
public sealed class MauiMediaPickerService : IMediaPickerService
{
    /// <summary>The longest edge of a photo when the caller names none: enough for a profile picture.</summary>
    private const int MaxPhotoDimension = 1024;
    private const int PhotoQuality = 85;

#if ANDROID
    /// <summary>
    /// The avatar upload cap the consumers enforce (ADR-045: 2 MB). A picked original at or under it
    /// with no EXIF rotation is uploaded as picked; a larger one is downscaled so it still fits.
    /// </summary>
    private const long DownscaleAboveBytes = 2 * 1024 * 1024;
#endif

    /// <inheritdoc />
    public bool IsSupported => MediaPicker.Default.IsCaptureSupported || DeviceInfo.Current.Platform != DevicePlatform.WinUI;

    /// <inheritdoc />
    public Task<PickedMedia?> PickPhotoAsync(CancellationToken cancellationToken = default) =>
#pragma warning disable CS0618 // PickPhotoAsync is "obsolete" in favor of the multi-select PickPhotosAsync; an avatar is exactly one photo
#if ANDROID
        PickOriginalAsync(() => MediaPicker.Default.PickPhotoAsync(), cancellationToken);
#else
        PickCoreAsync(() => MediaPicker.Default.PickPhotoAsync(UploadOptions(MaxPhotoDimension)), cancellationToken);
#endif
#pragma warning restore CS0618

    /// <inheritdoc />
    /// <remarks>
    /// The capture-support probe runs inside the guarded pick, so a platform fault while resolving
    /// the camera intent also surfaces as <see langword="null"/> rather than a throw.
    /// </remarks>
    public Task<PickedMedia?> CapturePhotoAsync(CancellationToken cancellationToken = default) =>
        CapturePhotoAsync(MaxPhotoDimension, cancellationToken);

    /// <inheritdoc />
    public Task<PickedMedia?> CapturePhotoAsync(int maxEdgePixels, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEdgePixels);

        return PickCoreAsync(
            () => MediaPicker.Default.IsCaptureSupported
                ? MediaPicker.Default.CapturePhotoAsync(UploadOptions(maxEdgePixels))
                : Task.FromResult<FileResult?>(null),
            cancellationToken);
    }

    /// <summary>
    /// The platform resize (every capture, and a pick off Android). Rotation is applied to the pixels because the metadata that records the
    /// orientation is dropped, which also keeps the capture's location off the upload. The platform
    /// returns the original file when it cannot process one, so a caller with a size limit still
    /// has to check it.
    /// </summary>
    private static MediaPickerOptions UploadOptions(int maxEdgePixels) => new()
    {
        MaximumWidth = maxEdgePixels,
        MaximumHeight = maxEdgePixels,
        CompressionQuality = PhotoQuality,
        RotateImage = true,
        PreserveMetaData = false,
    };

    private static async Task<PickedMedia?> PickCoreAsync(Func<Task<FileResult?>> pick, CancellationToken cancellationToken)
    {
        try
        {
            var file = await pick().ConfigureAwait(false);
            if (file is null)
            {
                return null;
            }

            // Checked before the stream is opened, not after: throwing between OpenReadAsync and the
            // PickedMedia that owns the stream would leak the file handle, since nothing downstream
            // has anything to dispose yet. A cancellation that lands during OpenReadAsync simply
            // returns the picked media, which the caller disposes as usual.
            cancellationToken.ThrowIfCancellationRequested();

            var stream = await file.OpenReadAsync().ConfigureAwait(false);
            return new PickedMedia(stream, file.FileName, file.ContentType ?? "application/octet-stream");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Picking is best-effort: a denied permission, a camera the device cannot resolve, or any
            // other platform failure is null (the caller tells the user), never a throw. The caller's
            // own cancellation still propagates.
            return null;
        }
    }

#if ANDROID
    /// <summary>
    /// Picks the photo with no platform processing, then re-encodes it only when it is larger than
    /// <see cref="DownscaleAboveBytes"/> or carries an EXIF rotation; otherwise the original bytes go
    /// to the caller unchanged, so a corrupt file reaches the server as it is.
    /// </summary>
    private static async Task<PickedMedia?> PickOriginalAsync(Func<Task<FileResult?>> pick, CancellationToken cancellationToken)
    {
        try
        {
            var file = await pick().ConfigureAwait(false);
            if (file is null)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();

            var original = new MemoryStream();
            var source = await file.OpenReadAsync().ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                await source.CopyToAsync(original, cancellationToken).ConfigureAwait(false);
            }

            var bytes = original.ToArray();
            var rotation = ExifRotationDegrees(bytes);
            if (original.Length <= DownscaleAboveBytes && rotation == 0)
            {
                original.Position = 0;
                return new PickedMedia(original, file.FileName, file.ContentType ?? "application/octet-stream");
            }

            var encoded = Downscale(bytes, rotation);
            if (encoded is null)
            {
                // Not decodable here: hand over the original, which the caller's size check or the
                // server's decode then refuses with a message.
                original.Position = 0;
                return new PickedMedia(original, file.FileName, file.ContentType ?? "application/octet-stream");
            }

            await original.DisposeAsync().ConfigureAwait(false);
            return new PickedMedia(encoded, Path.ChangeExtension(file.FileName, ".jpg"), "image/jpeg");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort, as PickCoreAsync: any platform failure is null, never a throw.
            return null;
        }
    }

    /// <summary>The clockwise rotation the photo's EXIF orientation asks for, or 0 when it has none.</summary>
    private static int ExifRotationDegrees(byte[] bytes)
    {
        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var exif = new Android.Media.ExifInterface(input);

            // EXIF orientation 3, 6 and 8 are the plain rotations; the mirrored ones are left as shot.
            return exif.GetAttributeInt(Android.Media.ExifInterface.TagOrientation, 1) switch
            {
                3 => 180,
                6 => 90,
                8 => 270,
                _ => 0,
            };
        }
        catch (Java.IO.IOException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Decodes the photo at a power-of-two sample size near <see cref="MaxPhotoDimension"/>, scales
    /// the longer edge to it, applies <paramref name="rotation"/>, and encodes a JPEG with no metadata.
    /// </summary>
    /// <returns>The JPEG, or <see langword="null"/> when the bytes do not decode.</returns>
    private static MemoryStream? Downscale(byte[] bytes, int rotation)
    {
        using var bounds = new Android.Graphics.BitmapFactory.Options { InJustDecodeBounds = true };
        Android.Graphics.BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, bounds);
        if (bounds.OutWidth <= 0 || bounds.OutHeight <= 0)
        {
            return null;
        }

        var sampleSize = 1;
        while (Math.Max(bounds.OutWidth, bounds.OutHeight) / (sampleSize * 2) >= MaxPhotoDimension)
        {
            sampleSize *= 2;
        }

        using var sampling = new Android.Graphics.BitmapFactory.Options { InSampleSize = sampleSize };
        using var sampled = Android.Graphics.BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, sampling);
        if (sampled is null)
        {
            return null;
        }

        var scale = Math.Min(1f, MaxPhotoDimension / (float)Math.Max(sampled.Width, sampled.Height));
        using var matrix = new Android.Graphics.Matrix();
        matrix.PostScale(scale, scale);
        matrix.PostRotate(rotation);
        using var output = Android.Graphics.Bitmap.CreateBitmap(sampled, 0, 0, sampled.Width, sampled.Height, matrix, true);

        var encoded = new MemoryStream();
        if (!output.Compress(Android.Graphics.Bitmap.CompressFormat.Jpeg!, PhotoQuality, encoded))
        {
            encoded.Dispose();
            return null;
        }

        encoded.Position = 0;
        return encoded;
    }
#endif
}
