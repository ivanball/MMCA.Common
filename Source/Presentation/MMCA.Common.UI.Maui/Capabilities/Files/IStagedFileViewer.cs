namespace MMCA.Common.UI.Maui.Capabilities.Files;

/// <summary>
/// Opens a staged file for viewing in an app that handles its content type (Android VIEW), which is
/// how a calendar file reaches the calendar apps: they register only VIEW for <c>text/calendar</c>, so
/// the share sheet never offers them. <see cref="MauiSensitiveFileSaver"/> tries it first for a calendar
/// file and falls back to the share sheet when it answers <see langword="false"/>.
/// </summary>
public interface IStagedFileViewer
{
    /// <summary>Opens <paramref name="filePath"/> for viewing.</summary>
    /// <param name="title">The title of the app chooser.</param>
    /// <param name="filePath">The staged file.</param>
    /// <param name="contentType">The file's MIME type.</param>
    /// <param name="cancellationToken">Cancels the hand-off.</param>
    /// <returns><see langword="true"/> when an app was asked to open the file; <see langword="false"/> when
    /// the platform cannot, so the caller shares it instead. Never throws for a platform failure.</returns>
    Task<bool> TryViewAsync(string title, string filePath, string contentType, CancellationToken cancellationToken = default);
}
