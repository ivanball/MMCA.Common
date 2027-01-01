using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.RateLimiting;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Auth;

/// <summary>
/// Implements brute-force and rate-limiting protection: the counters live in <see cref="ICounterStore"/>
/// (atomic, fixed window) and the lockout flag and its expiry in <see cref="ICacheService"/>.
/// <list type="bullet">
///   <item><b>Login lockout</b>: after <see cref="LoginProtectionSettings.MaxFailedAttempts"/>
///     failures of one account from one client network (IPv4 /24, IPv6 /64), applies exponential
///     backoff lockout (1s, 2s, 4s, ...) capped at <see cref="LoginProtectionSettings.MaxLockoutSeconds"/>
///     to that network only, and after <see cref="LoginProtectionSettings.MaxFailedAttemptsPerAccount"/>
///     failures from any networks, to the account everywhere (STRIDE-D-002).</item>
///   <item><b>Registration rate limit</b>: limits registrations per IP address within a
///     configurable time window.</item>
/// </list>
/// <para>
/// <b>The lockout keeps working through a cache outage.</b> The cache never turns its own outage into an
/// error (<c>CacheSettings</c>): the shipped one answers a miss and drops a write, so a lockout kept
/// only there would lapse for the outage's length. A lockout is therefore also recorded as a counter
/// in <see cref="ICounterStore"/>, which counts in this process on a Redis fault, and the check
/// honors either, so a lockout tripped during an outage applies per replica. One recorded in Redis
/// before a Redis outage is out of reach until Redis answers again, because the in-process count
/// starts empty. Only when the counter store fails as well does a check answer success (with a
/// warning log) rather than refuse every sign-in. Cancellation of the caller's own token still
/// propagates.
/// </para>
/// <para>
/// <b>The lockout carries its remaining time.</b> Beside the boolean lockout flag, a lockout also
/// stores the instant it ends (Unix milliseconds, under a key of its own with the same lifetime), and
/// the <c>Auth.TooManyAttempts</c> error carries the time left as <see cref="Error.RetryAfter"/>, which
/// the API answers as a <c>Retry-After</c> header. The flag stays the authority on whether the account
/// is locked, so a flag written before the expiry key existed still reads as locked, just without a
/// retry hint.
/// </para>
/// <para>
/// <b>Lockouts are per tenant.</b> Under multi-tenancy every lockout key carries the tenant, so a
/// successful sign-in in one tenant never clears the failures counted against an account of another,
/// and a lockout in one never locks the other. The registration limit counts an address of the network,
/// not an account, and stays one count for the whole host.
/// </para>
/// </summary>
public sealed partial class LoginProtectionService(
    ICacheService cacheService,
    ICounterStore counterStore,
    IOptions<LoginProtectionSettings> settings,
    ILogger<LoginProtectionService>? logger = null,
    TimeProvider? timeProvider = null,
    ITenantContext? tenantContext = null) : ILoginProtectionService
{
    /// <summary>How many hex characters of the key's hash a lockout log line carries (48 bits).</summary>
    private const int LogKeyHashLength = 12;

    /// <summary>
    /// The authentication meter name, shared with the sign-in, refresh-reuse and administrative-action
    /// counters declared in MMCA.Common.Application and MMCA.Common.API (duplicated as a literal: those
    /// declare their instruments in the assembly that records them).
    /// </summary>
    private const string AuthMeterName = "MMCA.Common.Auth";

    private static readonly Meter AuthMeter = new(AuthMeterName);

    /// <summary>
    /// One increment per lockout entered, tagged only with its scope (<c>network</c> or <c>account</c>):
    /// never an address, a key hash or a client IP.
    /// </summary>
    private static readonly Counter<long> Lockouts = AuthMeter.CreateCounter<long>(
        "mmca.auth.lockout",
        unit: "{event}",
        description: "Count of accounts entering sign-in lockout.");

    private readonly LoginProtectionSettings _settings = settings.Value;
    private readonly ILogger _logger = logger ?? NullLogger<LoginProtectionService>.Instance;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    public async Task<Result> CheckRegistrationRateLimitAsync(string? ipAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(ipAddress))
        {
            return Result.Success();
        }

        var key = RegistrationKey(ipAddress);
        long registrationCount;
        try
        {
            registrationCount = await counterStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            LogCacheUnavailable(_logger, nameof(CheckRegistrationRateLimitAsync), ex);
            return Result.Success();
        }

        // A rate limit is a 429 with a Retry-After, as the lockout is, never a 401 a client would read
        // as an expired session. The counter store exposes no remaining lifetime, so the hint is the
        // full window: the wait is at most that long.
        return registrationCount >= _settings.MaxRegistrationsPerIpPerHour
            ? Result.Failure(Error.TooManyRequests(
                "Auth.RegistrationRateLimitExceeded",
                "Too many registration attempts. Please try again later.",
                nameof(CheckRegistrationRateLimitAsync)) with
            {
                RetryAfter = TimeSpan.FromMinutes(_settings.RegistrationRateLimitWindowMinutes),
            })
            : Result.Success();
    }

    /// <inheritdoc />
    public async Task IncrementRegistrationCountAsync(string? ipAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(ipAddress))
        {
            return;
        }

        // A fixed window anchored to the first registration from this address.
        try
        {
            await counterStore.IncrementAsync(
                RegistrationKey(ipAddress),
                TimeSpan.FromMinutes(_settings.RegistrationRateLimitWindowMinutes),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            LogCacheUnavailable(_logger, nameof(IncrementRegistrationCountAsync), ex);
        }
    }

    /// <summary>
    /// The registration counter key carries a hex SHA-256 of the client's partition key, never the IP
    /// itself, for the reason <c>EmailIdentity.KeySegment</c> documents: a key travels further than
    /// the entry it names (Redis key names, the two-level cache's read-fault warnings, Redis client
    /// exception text), and none of those places may carry a client address.
    /// </summary>
    /// <remarks>
    /// The partition key is the one every per-IP limiter uses (<see cref="ClientAddressKey"/>): an IPv6
    /// address counts as its /64 and an IPv4-mapped address as its IPv4 form, so rotating addresses
    /// inside one /64 does not buy a fresh registration allowance. It is applied here, not where the
    /// controller reads the address, because that same address is stored on the session record that
    /// sign-in history shows, which must keep the real address.
    /// </remarks>
    private static string RegistrationKey(string ipAddress) => $"registration:ip:{IpKeySegment(ipAddress)}";

    private static string IpKeySegment(string ipAddress) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ClientAddressKey.For(ipAddress))));

    /// <summary>
    /// Every cache fault counts as an outage except the caller's own cancellation, which keeps
    /// propagating. A cancellation the caller did not request (a store-side timeout) is an outage.
    /// </summary>
    private static bool IsCacheOutage(Exception exception, CancellationToken cancellationToken) =>
        exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    /// <summary>
    /// The protection key as it may appear in a log: the first <see cref="LogKeyHashLength"/> hex
    /// characters of the key's SHA-256 segment (<c>EmailIdentity.KeySegment</c>). Enough to correlate
    /// repeated lockouts of one account, never the address: a full unsalted digest of a guessable
    /// address is reversible by trying candidates, a 48-bit prefix matches too many to name one.
    /// </summary>
    private static string LogKeyHash(string email) => EmailIdentity.KeySegment(email)[..LogKeyHashLength];

    // The operation name is logged, never the key: the keys are derived from the email address or client IP.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Login protection could not reach the cache during {Operation}; a lockout recorded in the counter store still applies, and anything else fails open.")]
    private static partial void LogCacheUnavailable(ILogger logger, string operation, Exception exception);

    // A truncated hash of the protection key, never the key or the address it is derived from.
    [LoggerMessage(Level = LogLevel.Information, Message = "Login protection recorded a failed attempt for key {KeyHash}; {AttemptCount} in the current window")]
    private static partial void LogFailedAttemptRecorded(ILogger logger, string keyHash, long attemptCount);

    // A truncated hash of the protection key, never the key or the address it is derived from.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Login protection lockout tripped for key {KeyHash}; locked out for {LockoutSeconds}s ({LockoutScope} scope)")]
    private static partial void LogLockoutTripped(ILogger logger, string keyHash, int lockoutSeconds, string lockoutScope);
}
