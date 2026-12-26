using Microsoft.Extensions.Logging;

namespace MMCA.Common.UI.Maui.Capabilities.DeviceStorage;

/// <summary>
/// Runs a write to the device's settings. A failed one is logged and reported to the caller instead of
/// thrown: losing a remembered theme or language must not break the page that changed it.
/// </summary>
internal static class BestEffortSave
{
    private static readonly Action<ILogger, string, Exception?> LogFailed = LoggerMessage.Define<string>(
        LogLevel.Warning,
        new EventId(1, "DeviceSettingNotSaved"),
        "The device setting {Key} could not be saved.");

    /// <summary>Runs <paramref name="write"/>.</summary>
    /// <param name="key">The setting's key, for the log.</param>
    /// <param name="write">The platform write.</param>
    /// <param name="logger">Where a failure goes; none is fine.</param>
    /// <returns><see langword="true"/> when the write went through.</returns>
    public static bool Try(string key, Action write, ILogger? logger)
    {
        try
        {
            write();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger is not null)
            {
                LogFailed(logger, key, ex);
            }

            return false;
        }
    }
}
