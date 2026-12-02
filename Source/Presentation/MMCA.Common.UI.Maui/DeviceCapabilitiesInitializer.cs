using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.UI.Maui.Capabilities.Notifications;
using MMCA.Common.UI.Services.Capabilities.Navigation;
using Plugin.LocalNotification;
using Plugin.LocalNotification.EventArgs;

namespace MMCA.Common.UI.Maui;

/// <summary>
/// Runs when the MAUI app is built: bridges notification taps into
/// <see cref="IDeepLinkDispatcher"/>. A tap on a scheduled reminder carries its
/// app-relative route in <c>ReturningData</c>; publishing it here lets the shared
/// <c>DeepLinkListener</c> component navigate once the Blazor router is alive, including
/// cold starts, where the dispatcher buffers the route until first render. A route that is not
/// safe to publish is dropped and logged rather than thrown out of the plugin's tap callback.
/// </summary>
public sealed class DeviceCapabilitiesInitializer : IMauiInitializeService
{
    /// <inheritdoc />
    public void Initialize(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var dispatcher = services.GetService<IDeepLinkDispatcher>();
        if (dispatcher is null)
        {
            return;
        }

        var logger = services.GetService<ILoggerFactory>()?.CreateLogger<DeviceCapabilitiesInitializer>()
            ?? (ILogger)NullLogger.Instance;
        LocalNotificationCenter.Current.NotificationActionTapped += args => OnNotificationTapped(dispatcher, logger, args);
    }

    private static void OnNotificationTapped(IDeepLinkDispatcher dispatcher, ILogger logger, NotificationActionEventArgs args)
    {
        if (args.IsDismissed)
        {
            return;
        }

        _ = NotificationTapRoute.TryPublish(dispatcher, args.Request?.ReturningData, logger);
    }
}
