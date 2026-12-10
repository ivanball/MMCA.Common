using System.ComponentModel.DataAnnotations;

namespace MMCA.Common.Infrastructure.Auth;

/// <summary>
/// Configuration settings for login brute-force protection and registration rate limiting.
/// Bound from the <c>LoginProtection</c> configuration section.
/// </summary>
public sealed class LoginProtectionSettings
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "LoginProtection";

    /// <summary>
    /// Maximum number of failed login attempts of one account from one client network (IPv4 /24,
    /// IPv6 /64; one shared bucket per account when the address is unknown) before exponential
    /// lockout is applied to that network.
    /// </summary>
    [Range(1, 100)]
    public int MaxFailedAttempts { get; init; } = 5;

    /// <summary>
    /// The per-account ceiling: failures of one account from ANY networks within
    /// <see cref="FailedAttemptWindowMinutes"/> after which the account is locked on every network
    /// (STRIDE-D-002). <see cref="MaxFailedAttempts"/> counts per account and client network, so this is
    /// the backstop against guessing spread across many networks; keep it well above
    /// <see cref="MaxFailedAttempts"/>, since anyone who knows the address can spend it. Defaults to 50.
    /// </summary>
    [Range(1, 100000)]
    public int MaxFailedAttemptsPerAccount { get; init; } = 50;

    /// <summary>
    /// Maximum lockout duration in seconds. Exponential backoff is capped at this value.
    /// </summary>
    [Range(1, 3600)]
    public int MaxLockoutSeconds { get; init; } = 300;

    /// <summary>
    /// Time window in minutes during which failed attempts are counted. After this window
    /// expires, the attempt counter resets automatically via cache expiration.
    /// </summary>
    [Range(1, 1440)]
    public int FailedAttemptWindowMinutes { get; init; } = 30;

    /// <summary>
    /// Maximum number of user registrations allowed per IP address within the rate limit window.
    /// </summary>
    [Range(1, 10000)]
    public int MaxRegistrationsPerIpPerHour { get; init; } = 10;

    /// <summary>
    /// Time window in minutes for the registration rate limit. Defaults to 60 minutes (1 hour).
    /// </summary>
    [Range(1, 1440)]
    public int RegistrationRateLimitWindowMinutes { get; init; } = 60;
}
