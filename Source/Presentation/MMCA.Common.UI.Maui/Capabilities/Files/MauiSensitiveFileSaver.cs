using MMCA.Common.UI.Services.Capabilities.Files;
using MMCA.Common.UI.Services.Capabilities.Interop;

namespace MMCA.Common.UI.Maui.Capabilities.Files;

/// <summary>
/// MAUI <see cref="ISensitiveFileSaver"/>: a native head cannot download through the WebView, so the
/// file is staged in the head's <see cref="SensitiveFileStagingFolder"/> (emptied before each write)
/// and handed to the share sheet (<see cref="IShareService"/>), which is where "save to Files" lives
/// on both platforms.
/// </summary>
public sealed class MauiSensitiveFileSaver : ISensitiveFileSaver
{
    private readonly IShareService _share;
    private readonly SensitiveFileStagingFolder _stagingFolder;

    /// <summary>Initializes the saver over the share sheet and the head's staging folder.</summary>
    /// <param name="share">The native share service.</param>
    /// <param name="stagingFolder">The head's dedicated staging folder.</param>
    public MauiSensitiveFileSaver(IShareService share, SensitiveFileStagingFolder stagingFolder)
    {
        _share = share;
        _stagingFolder = stagingFolder;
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
        return await _share.ShareFileAsync(shareTitle, filePath, contentType, cancellationToken).ConfigureAwait(false);
    }
}
