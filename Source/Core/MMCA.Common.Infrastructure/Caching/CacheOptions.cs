namespace MMCA.Common.Infrastructure.Caching;

/// <summary>
/// The framework's hard-coded cache TTL default, the source of truth for its value.
/// </summary>
/// <remarks>
/// To change the policy per host, configure the <c>Cache</c> section instead
/// (<c>MMCA.Common.Infrastructure.Caching.CacheSettings</c>), which defaults to what this class
/// exposes.
/// </remarks>
public static class CacheOptions
{
    /// <summary>
    /// Gets the default time-to-live applied when a caller passes no expiration (30 seconds). Every
    /// store defaults to this one value rather than a second hard-coded 30 seconds.
    /// </summary>
    public static TimeSpan DefaultDuration { get; } = TimeSpan.FromSeconds(30);
}
