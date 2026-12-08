using MMCA.Common.UI.Services.Capabilities.Files;
using MMCA.Common.UI.Services.Capabilities.Interop;

namespace MMCA.Common.UI.Maui.Capabilities.Files;

/// <summary>
/// MAUI <see cref="ISensitiveFileSaver"/>: a native head cannot download through the WebView, so the
/// file is staged in the head's <see cref="SensitiveFileStagingFolder"/> (emptied before each write)
/// and handed to the share sheet (<see cref="IShareService"/>), which is where "save to Files" lives
/// on both platforms. A calendar file (<c>text/calendar</c>) is first opened for viewing through the
/// <see cref="IStagedFileViewer"/>, because the calendar apps register only VIEW for it and so are
/// never offered by the share sheet; the share sheet stays the fallback.
/// </summary>
public sealed class MauiSensitiveFileSaver : ISensitiveFileSaver
{
    private const string CalendarContentType = "text/calendar";

    private readonly IShareService _share;
    private readonly SensitiveFileStagingFolder _stagingFolder;
    private readonly IStagedFileViewer? _viewer;

    /// <summary>Initializes the saver over the share sheet, the head's staging folder and the file viewer.</summary>
    /// <param name="share">The native share service.</param>
    /// <param name="stagingFolder">The head's dedicated staging folder.</param>
    /// <param name="viewer">Opens a calendar file for viewing; without one, every file is shared.</param>
    public MauiSensitiveFileSaver(IShareService share, SensitiveFileStagingFolder stagingFolder, IStagedFileViewer? viewer = null)
    {
        _share = share;
        _stagingFolder = stagingFolder;
        _viewer = viewer;
    }

    /// <inheritdoc />
    public async Task<bool> SaveAsync(
        string fileName,
        string contentType,
        byte[] content,
        string shareTitle,
        CancellationToken cancellationToken = default)
    {
        var filePath = await _stagingFolder.StageAsync(fileName, content, cancellationToken).ConfigureAwait(false);
        if (_viewer is not null
            && IsCalendar(contentType)
            && await _viewer.TryViewAsync(shareTitle, filePath, contentType, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        return await _share.ShareFileAsync(shareTitle, filePath, contentType, cancellationToken).ConfigureAwait(false);
    }

    // The media type alone: a "; charset=utf-8" parameter does not change what the file is.
    private static bool IsCalendar(string contentType)
    {
        var separator = contentType.IndexOf(';', StringComparison.Ordinal);
        var mediaType = (separator < 0 ? contentType : contentType[..separator]).Trim();
        return string.Equals(mediaType, CalendarContentType, StringComparison.OrdinalIgnoreCase);
    }
}
