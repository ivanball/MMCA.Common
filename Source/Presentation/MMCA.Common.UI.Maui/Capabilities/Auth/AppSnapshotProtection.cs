using MMCA.Common.UI.Services.Capabilities.DeviceStorage;

namespace MMCA.Common.UI.Maui.Capabilities.Auth;

/// <summary>
/// Keeps the app's screen out of the OS app-switcher snapshot while app lock is enabled
/// (<see cref="DevicePreferenceKeys.AppLockEnabled"/>). Android marks the activity window secure
/// (FLAG_SECURE: blank recents thumbnail, no screenshots or screen recording of the app); iOS and Mac
/// Catalyst cover the window with an opaque view when it resigns active and remove it when it becomes
/// active again. Windows has no switcher snapshot to protect. With app lock off nothing is changed.
/// <para>
/// The enabled state is read from the preference when the window is attached
/// (<c>AttachMmcaAppLifecycle</c>) and updated by <see cref="DeviceStorage.MauiDevicePreferences"/>
/// whenever the preference is written, so turning app lock on takes effect before the next trip to
/// the background.
/// </para>
/// </summary>
internal static class AppSnapshotProtection
{
#if IOS || MACCATALYST
    // Identifies the cover view among the window's subviews.
    private const int CoverTag = 0x4D4D4341;
#endif

    private static volatile bool _enabled;

    /// <summary>Whether app lock is enabled, as last read or written.</summary>
    public static bool IsEnabled => _enabled;

    /// <summary>Reads the app lock preference once and applies it. Never throws.</summary>
    /// <param name="preferences">The app's device preferences.</param>
    public static async Task InitializeAsync(IDevicePreferences preferences)
    {
        try
        {
            SetEnabled(await preferences.GetAsync(DevicePreferenceKeys.AppLockEnabled, false).ConfigureAwait(false));
        }
#pragma warning disable CA1031 // Do not catch general exception types - an unreadable preference means nothing says app lock is on, as BiometricGate reads it
        catch
#pragma warning restore CA1031
        {
            // Left as it was.
        }
    }

    /// <summary>Records whether app lock is enabled and applies it to the current window.</summary>
    /// <param name="enabled">Whether app lock is enabled.</param>
    public static void SetEnabled(bool enabled)
    {
        _enabled = enabled;
#if ANDROID
        MainThread.BeginInvokeOnMainThread(() => ApplySecureFlag(Platform.CurrentActivity));
#endif
    }

#if ANDROID
    /// <summary>The window became active: re-apply the window flag.</summary>
    /// <param name="window">The MAUI window.</param>
    public static void OnActivated(Window window) =>
        ApplySecureFlag(window.Handler?.PlatformView as Android.App.Activity ?? Platform.CurrentActivity);

    /// <summary>The window is resigning active: the OS takes its snapshot next, so the flag must hold now.</summary>
    /// <param name="window">The MAUI window.</param>
    public static void OnDeactivated(Window window) =>
        ApplySecureFlag(window.Handler?.PlatformView as Android.App.Activity ?? Platform.CurrentActivity);
#elif IOS || MACCATALYST
    /// <summary>The window became active: lift the cover.</summary>
    /// <param name="window">The MAUI window.</param>
    public static void OnActivated(Window window)
    {
        if (window.Handler?.PlatformView is UIKit.UIWindow platformWindow)
        {
            RemoveCover(platformWindow);
        }
    }

    /// <summary>The window is resigning active: the OS takes its snapshot next, so cover it now.</summary>
    /// <param name="window">The MAUI window.</param>
    public static void OnDeactivated(Window window)
    {
        if (!_enabled || window.Handler?.PlatformView is not UIKit.UIWindow platformWindow)
        {
            return;
        }

        RemoveCover(platformWindow);
#pragma warning disable CA2000 // The window owns the cover once added; RemoveCover detaches and disposes it
        platformWindow.AddSubview(new UIKit.UIView(platformWindow.Bounds)
        {
            Tag = CoverTag,
            BackgroundColor = UIKit.UIColor.SystemBackground,
            Opaque = true,
            AutoresizingMask = UIKit.UIViewAutoresizing.FlexibleWidth | UIKit.UIViewAutoresizing.FlexibleHeight,
        });
#pragma warning restore CA2000
    }
#else
    /// <summary>No app-switcher snapshot to protect on this platform.</summary>
    /// <param name="window">The MAUI window.</param>
    public static void OnActivated(Window window) => ArgumentNullException.ThrowIfNull(window);

    /// <summary>No app-switcher snapshot to protect on this platform.</summary>
    /// <param name="window">The MAUI window.</param>
    public static void OnDeactivated(Window window) => ArgumentNullException.ThrowIfNull(window);
#endif

#if ANDROID
    private static void ApplySecureFlag(Android.App.Activity? activity)
    {
        var platformWindow = activity?.Window;
        if (platformWindow is null)
        {
            return;
        }

        if (_enabled)
        {
            platformWindow.AddFlags(Android.Views.WindowManagerFlags.Secure);
        }
        else
        {
            platformWindow.ClearFlags(Android.Views.WindowManagerFlags.Secure);
        }
    }
#elif IOS || MACCATALYST
    private static void RemoveCover(UIKit.UIWindow platformWindow)
    {
        while (platformWindow.ViewWithTag(CoverTag) is { } cover)
        {
            cover.RemoveFromSuperview();
            cover.Dispose();
        }
    }
#endif
}
