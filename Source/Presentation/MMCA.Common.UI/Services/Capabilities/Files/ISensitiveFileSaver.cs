namespace MMCA.Common.UI.Services.Capabilities.Files;

/// <summary>
/// Hands the user a sensitive file the caller already holds in memory, such as the data-subject
/// (personal-data) export, the way the current head can receive one (ADR-042).
/// <list type="bullet">
///   <item>Browser heads (<c>AddBrowserDeviceCapabilities</c>, <see cref="BrowserSensitiveFileSaver"/>)
///     save it through MMCA.Common.UI's <c>file-download.js</c> as a temporary object URL. An
///     endpoint that needs the caller's bearer token cannot be a plain download link, so the caller
///     fetches the bytes through its authenticated client and passes them here.</item>
///   <item>MAUI heads (<c>UseMauiDeviceCapabilities</c> in MMCA.Common.UI.Maui) cannot download
///     through the WebView, so they stage the file in the head's own dedicated temp folder and open
///     the share sheet, which is where "save to Files" lives on both platforms. That folder is purged
///     of every file before each write, and wholesale at app start and on every identity transition;
///     the staged copy is never deleted after the share, because Android's share request returns when
///     the intent launches and a delete then would race the receiving app reading the file.</item>
///   <item>The default (<see cref="NullSensitiveFileSaver"/>) presents nothing.</item>
/// </list>
/// </summary>
public interface ISensitiveFileSaver
{
    /// <summary>
    /// Saves or shares <paramref name="content"/> under <paramref name="fileName"/>.
    /// </summary>
    /// <param name="fileName">
    /// The file name. Reduced with <see cref="SafeFileName.Reduce"/>; a value with nothing usable left
    /// throws, so a caller holding a server-suggested name reduces it first and supplies its own
    /// fallback.
    /// </param>
    /// <param name="contentType">The MIME type, which the native share sheet uses to pick target apps.</param>
    /// <param name="content">The file bytes.</param>
    /// <param name="shareTitle">The title shown on the native share sheet (unused by browser heads).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when a save or share surface was presented; <see langword="false"/> when
    /// none was (no share sheet accepted the file, the browser circuit is gone, or the head offers no
    /// way to save), so the caller
    /// can tell the user. A failed staging write or a failed browser save throws.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="fileName"/> has no usable file name.</exception>
    Task<bool> SaveAsync(
        string fileName,
        string contentType,
        byte[] content,
        string shareTitle,
        CancellationToken cancellationToken = default);
}
