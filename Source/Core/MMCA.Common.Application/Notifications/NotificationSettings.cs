using System.ComponentModel.DataAnnotations;

namespace MMCA.Common.Application.Notifications;

/// <summary>
/// Configuration for the notification inbox, bound from the <c>Notifications</c> section by
/// <c>AddNotificationInfrastructure(configuration)</c>. Every property has a default, so the section is
/// optional in <c>appsettings.json</c>.
/// </summary>
public sealed class NotificationSettings
{
    /// <summary>Configuration section name used for options binding.</summary>
    public const string SectionName = "Notifications";

    /// <summary>
    /// Gets how many recipients one delivery page covers. A send schedules its first page as an
    /// internal command (ADR-114); each page writes its recipients' inbox rows, runs the live and
    /// native legs for them and commits on its own, then schedules the next page. Smaller pages keep
    /// each transaction and each provider call short; larger pages mean fewer queue rows per send.
    /// </summary>
    [Range(1, 10000)]
    public int DeliveryPageSize { get; init; } = 500;

    /// <summary>
    /// Gets a value indicating whether the retention sweep runs on this host. Defaults to
    /// <see langword="true"/>; it only matters on a host that maps the notification tables (one that
    /// calls <c>AddNotificationInfrastructure</c>).
    /// </summary>
    public bool RetentionEnabled { get; init; } = true;

    /// <summary>
    /// Gets the number of days an inbox row (<c>UserNotification</c>) and its sent notification
    /// (<c>PushNotification</c>) are kept before the retention sweep soft-deletes them. They then leave
    /// every inbox, unread count and send-history read.
    /// </summary>
    [Range(1, 3650)]
    public int RetentionDays { get; init; } = 90;

    /// <summary>Gets how often, in hours, the retention sweep runs.</summary>
    [Range(1, 168)]
    public int CleanupIntervalHours { get; init; } = 24;
}
