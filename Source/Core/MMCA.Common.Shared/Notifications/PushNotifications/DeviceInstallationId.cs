using System.Diagnostics.CodeAnalysis;

namespace MMCA.Common.Shared.Notifications.PushNotifications;

/// <summary>
/// The one shape check for a client-supplied push installation id (ADR-044), applied to both the
/// upsert body and the delete route value. Every vendor adapter builds an address from the id (a hub
/// REST path, a Firestore document path, a DynamoDB key), so it is limited to letters, digits,
/// <c>-</c> and <c>_</c>, at most <see cref="MaxLength"/> characters: a <c>/</c>, <c>..</c>,
/// <c>%</c> or <c>?</c> can never steer the vendor call. The framework's own client mints a GUID in
/// its "N" form, which always passes.
/// </summary>
public static class DeviceInstallationId
{
    /// <summary>The longest installation id accepted.</summary>
    public const int MaxLength = 128;

    /// <summary>
    /// Whether <paramref name="value"/> is a usable installation id: 1 to <see cref="MaxLength"/>
    /// ASCII letters, digits, <c>-</c> or <c>_</c>.
    /// </summary>
    /// <param name="value">The client-supplied id.</param>
    /// <returns><see langword="true"/> when the id may reach a vendor adapter.</returns>
    public static bool IsValid([NotNullWhen(true)] string? value) =>
        value is { Length: > 0 and <= MaxLength } && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
