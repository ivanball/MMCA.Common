namespace MMCA.Common.UI.Services.Capabilities.Media;

/// <summary>
/// Picks or captures a photo on native heads (ADR-045, avatar upload). Implementations own the
/// permission flow (photo library / camera) and never throw; a denied permission or cancelled
/// picker returns <see langword="null"/>. Web heads keep the null default and render a plain
/// <c>InputFile</c> instead - the affordance switch, not a degraded path.
/// </summary>
public interface IMediaPickerService
{
    /// <summary>Whether native photo picking is available on this head.</summary>
    bool IsSupported { get; }

    /// <summary>Opens the photo picker. Returns <see langword="null"/> when cancelled or unavailable.</summary>
    Task<PickedMedia?> PickPhotoAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the camera to capture a photo, scaled down to the size a profile picture needs (1024
    /// pixels on the longer edge). Returns <see langword="null"/> when cancelled, denied, or unavailable.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0027:API with optional parameter(s) should have the most parameters amongst its public overloads", Justification = "The overload that takes a size requires both of its arguments, so no call is ambiguous.")]
    Task<PickedMedia?> CapturePhotoAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the camera to capture a photo, scaled down to <paramref name="maxEdgePixels"/> on the
    /// longer edge when it is larger. For a photo that is shown bigger than a profile picture, such as
    /// a product image. Returns <see langword="null"/> when cancelled, denied, or unavailable. An
    /// implementation without its own version returns the photo at its usual size.
    /// </summary>
    /// <param name="maxEdgePixels">The longest edge the caller keeps, in pixels. Must be positive.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The photo, or <see langword="null"/>.</returns>
    Task<PickedMedia?> CapturePhotoAsync(int maxEdgePixels, CancellationToken cancellationToken) => CapturePhotoAsync(cancellationToken);
}

/// <summary>
/// A picked or captured photo. Dispose the stream after upload. Deliberately a class rather
/// than a record: a record's <c>IEquatable&lt;T&gt;</c> is a generic WinRT interface, which
/// trips CsWinRT AOT generation (CsWinRT1030) on the windows TFM of UI.Maui.
/// </summary>
/// <param name="content">The photo bytes, positioned at the start.</param>
/// <param name="fileName">The original or generated file name.</param>
/// <param name="contentType">The MIME type as reported by the platform.</param>
public sealed class PickedMedia(Stream content, string fileName, string contentType) : IDisposable
{
    /// <summary>Gets the photo bytes, positioned at the start.</summary>
    public Stream Content { get; } = content;

    /// <summary>Gets the original or generated file name.</summary>
    public string FileName { get; } = fileName;

    /// <summary>Gets the MIME type as reported by the platform.</summary>
    public string ContentType { get; } = contentType;

    /// <inheritdoc />
    public void Dispose() => Content.Dispose();
}
