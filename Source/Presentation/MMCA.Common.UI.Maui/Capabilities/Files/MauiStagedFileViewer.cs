namespace MMCA.Common.UI.Maui.Capabilities.Files;

/// <summary>
/// MAUI <see cref="IStagedFileViewer"/>: on Android it opens the staged file with a VIEW intent
/// (<c>Launcher.OpenAsync(OpenFileRequest)</c>), where the calendar apps are registered for
/// <c>text/calendar</c>. The other platforms answer <see langword="false"/>, so they keep the share sheet.
/// <para>
/// Android shows its chooser, and MAUI reports success, even when no app can open the file. So the package
/// manager is asked first. Since Android 11 it only names apps the head declared an interest in: list the
/// VIEW action with the content type under <c>queries</c> in the head's <c>AndroidManifest.xml</c>, or every
/// file goes to the share sheet.
/// </para>
/// </summary>
public sealed class MauiStagedFileViewer : IStagedFileViewer
{
    /// <inheritdoc />
    public async Task<bool> TryViewAsync(string title, string filePath, string contentType, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return CanView(contentType)
                && await Launcher.Default.OpenAsync(new OpenFileRequest(title, new ReadOnlyFile(filePath, contentType))).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Any platform failure: the caller shares the file instead.
            return false;
        }
    }

    private static bool CanView(string contentType)
    {
#if ANDROID
        var context = global::Android.App.Application.Context;
        using var intent = new global::Android.Content.Intent(global::Android.Content.Intent.ActionView);

        // The shape of the intent the launcher sends: a content address plus the type.
        intent.SetDataAndType(global::Android.Net.Uri.Parse("content://" + context.PackageName + "/file"), contentType);
        return context.PackageManager is { } packages && intent.ResolveActivity(packages) is not null;
#else
        _ = contentType;
        return false;
#endif
    }
}
