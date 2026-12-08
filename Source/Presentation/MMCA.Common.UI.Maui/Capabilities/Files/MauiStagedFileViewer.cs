namespace MMCA.Common.UI.Maui.Capabilities.Files;

/// <summary>
/// MAUI <see cref="IStagedFileViewer"/>: on Android it opens the staged file with a VIEW intent
/// (<c>Launcher.OpenAsync(OpenFileRequest)</c>), where the calendar apps are registered for
/// <c>text/calendar</c>. The other platforms answer <see langword="false"/>, so they keep the share sheet.
/// </summary>
public sealed class MauiStagedFileViewer : IStagedFileViewer
{
    /// <inheritdoc />
    public async Task<bool> TryViewAsync(string title, string filePath, string contentType, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();

        if (DeviceInfo.Current.Platform != DevicePlatform.Android)
        {
            return false;
        }

        try
        {
            return await Launcher.Default.OpenAsync(new OpenFileRequest(title, new ReadOnlyFile(filePath, contentType))).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No activity resolved, or any other platform failure: the caller shares the file instead.
            return false;
        }
    }
}
