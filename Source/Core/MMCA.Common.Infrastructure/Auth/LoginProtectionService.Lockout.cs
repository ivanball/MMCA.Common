using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.RateLimiting;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Auth;

/// <content>
/// The sign-in lockout (ADR-029, STRIDE-D-002), counted in two scopes at once.
/// <list type="bullet">
///   <item><b>Network</b>: the account on one client network (IPv4 /24, IPv6 /64, an IPv4-mapped
///     address as its IPv4 form), locked after <see cref="LoginProtectionSettings.MaxFailedAttempts"/>.
///     A lockout tripped from one network never refuses another, so knowing an address is no longer
///     enough to keep its owner out. Every request with no usable address shares one "unknown network"
///     bucket per account, which never stands in for a known network.</item>
///   <item><b>Account</b>: the account on every network, locked after the much higher
///     <see cref="LoginProtectionSettings.MaxFailedAttemptsPerAccount"/>, the backstop against
///     guessing spread across many networks.</item>
/// </list>
/// <para>
/// The unknown-network bucket keeps the key shape this service used before the scopes existed
/// (<c>login:attempts:{account}</c>), so the callers that pass no address (the signed-in password and
/// two-factor checks, keyed by user id) behave exactly as before. A known network appends
/// <c>:net:{hash}</c>; the account scope has keys of its own (<c>login:account-*</c>). Every key
/// carries hashes only, never an address.
/// </para>
/// </content>
public sealed partial class LoginProtectionService
{
    private const string NetworkScopeName = "network";
    private const string AccountScopeName = "account";
    private const string LockoutScopeTag = "mmca.auth.lockout.scope";

#pragma warning disable S1133 // Deprecated on purpose (STRIDE-D-002): kept so existing callers and implementations compile.
    /// <inheritdoc />
    [Obsolete("Pass the client address so a lockout applies to the network the failures came from: use the overload that takes clientIpAddress (STRIDE-D-002).")]
    public Task<Result> CheckLockoutAsync(string email, CancellationToken cancellationToken = default) =>
        CheckLockoutAsync(email, clientIpAddress: null, cancellationToken);
#pragma warning restore S1133

    /// <inheritdoc />
    public async Task<Result> CheckLockoutAsync(string email, string? clientIpAddress, CancellationToken cancellationToken = default)
    {
        // The network scope first: an unlocked sign-in reads it and the account scope, a locked one
        // stops at whichever holds the lockout.
        var (isLockedOut, retryAfter, fault) = await ReadLockoutAsync(
            NetworkScope(email, clientIpAddress), cacheIsDown: false, cancellationToken).ConfigureAwait(false);
        if (!isLockedOut)
        {
            // A cache that just failed is not asked again: the account scope goes to its marker.
            Exception? accountFault;
            (isLockedOut, retryAfter, accountFault) = await ReadLockoutAsync(
                AccountScope(email), cacheIsDown: fault is not null, cancellationToken).ConfigureAwait(false);
            fault ??= accountFault;
        }

        if (fault is not null)
        {
            LogCacheUnavailable(_logger, nameof(CheckLockoutAsync), fault);
        }

        if (!isLockedOut)
        {
            return Result.Success();
        }

        var lockedOut = Error.TooManyRequests(
            "Auth.TooManyAttempts",
            "Too many failed login attempts. Please try again later.",
            nameof(CheckLockoutAsync));
        return Result.Failure(lockedOut with { RetryAfter = retryAfter });
    }

#pragma warning disable S1133 // Deprecated on purpose (STRIDE-D-002): kept so existing callers and implementations compile.
    /// <inheritdoc />
    [Obsolete("Pass the client address so a lockout applies to the network the failures came from: use the overload that takes clientIpAddress (STRIDE-D-002).")]
    public Task IncrementFailedAttemptsAsync(string email, CancellationToken cancellationToken = default) =>
        IncrementFailedAttemptsAsync(email, clientIpAddress: null, cancellationToken);
#pragma warning restore S1133

    /// <inheritdoc />
    public async Task IncrementFailedAttemptsAsync(string email, string? clientIpAddress, CancellationToken cancellationToken = default)
    {
        var (networkCount, fault) = await RecordFailureAsync(email, NetworkScope(email, clientIpAddress), cancellationToken).ConfigureAwait(false);
        var (_, accountFault) = await RecordFailureAsync(email, AccountScope(email), cancellationToken).ConfigureAwait(false);
        if ((fault ?? accountFault) is { } outage)
        {
            LogCacheUnavailable(_logger, nameof(IncrementFailedAttemptsAsync), outage);
        }

        if (networkCount is not { } count || !_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        var keyHash = LogKeyHash(email);
        LogFailedAttemptRecorded(_logger, keyHash, count);
    }

#pragma warning disable S1133 // Deprecated on purpose (STRIDE-D-002): kept so existing callers and implementations compile.
    /// <inheritdoc />
    [Obsolete("Pass the client address so a lockout applies to the network the failures came from: use the overload that takes clientIpAddress (STRIDE-D-002).")]
    public Task ResetFailedAttemptsAsync(string email, CancellationToken cancellationToken = default) =>
        ResetFailedAttemptsAsync(email, clientIpAddress: null, cancellationToken);
#pragma warning restore S1133

    /// <inheritdoc />
    public async Task ResetFailedAttemptsAsync(string email, string? clientIpAddress, CancellationToken cancellationToken = default)
    {
        var fault = await ResetScopeAsync(NetworkScope(email, clientIpAddress), cancellationToken).ConfigureAwait(false);
        var accountFault = await ResetScopeAsync(AccountScope(email), cancellationToken).ConfigureAwait(false);
        if ((fault ?? accountFault) is { } outage)
        {
            LogCacheUnavailable(_logger, nameof(ResetFailedAttemptsAsync), outage);
        }
    }

    /// <summary>
    /// Whether <paramref name="scope"/> is locked, the time left when its expiry is known, and the cache
    /// fault met on the way (logged once by the caller, not once per scope).
    /// </summary>
    private async Task<(bool IsLockedOut, TimeSpan? RetryAfter, Exception? Fault)> ReadLockoutAsync(
        LockoutScope scope,
        bool cacheIsDown,
        CancellationToken cancellationToken)
    {
        var isLockedOut = false;
        TimeSpan? retryAfter = null;
        Exception? fault = null;
        try
        {
            if (cacheIsDown)
            {
                return await IsMarkedLockedOutAsync(scope, cancellationToken).ConfigureAwait(false)
                    ? (true, null, null)
                    : (false, null, null);
            }

            // Read from the shared store, never from this replica's L1 copy: a reset clears only the
            // resetting replica's L1, so a local read would keep another replica locking the account
            // out for up to the local cache duration after the lockout was lifted.
            isLockedOut = await cacheService.GetFromSharedStoreAsync<bool?>(scope.Lockout, cancellationToken).ConfigureAwait(false) ?? false;

            // The expiry is read only for a scope that is locked, so an unlocked check costs one read.
            if (isLockedOut)
            {
                var lockedUntil = await cacheService.GetFromSharedStoreAsync<long?>(scope.LockoutUntil, cancellationToken).ConfigureAwait(false);
                retryAfter = RemainingLockout(lockedUntil);
            }
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            fault = ex;
        }

        // The flag can be absent because the cache is down (the shipped cache answers a miss), so the
        // counter-store marker decides too. Read only when the flag says unlocked.
        return isLockedOut || await IsMarkedLockedOutAsync(scope, cancellationToken).ConfigureAwait(false)
            ? (true, retryAfter, fault)
            : (false, null, fault);
    }

    /// <summary>
    /// Whether the counter-store lockout marker is live. A counter store that fails too answers
    /// <see langword="false"/>: with both stores down the check fails open rather than refusing everyone.
    /// </summary>
    private async Task<bool> IsMarkedLockedOutAsync(LockoutScope scope, CancellationToken cancellationToken)
    {
        try
        {
            return await counterStore.GetAsync(scope.Marker, cancellationToken).ConfigureAwait(false) > 0;
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            return false;
        }
    }

    /// <summary>
    /// The time left until <paramref name="lockedUntilUnixMilliseconds"/>, or <see langword="null"/>
    /// when no expiry was stored (a lockout written before the expiry key existed) or it has already
    /// passed while the flag lives on. A zero hint would tell the client to retry into the lockout.
    /// </summary>
    private TimeSpan? RemainingLockout(long? lockedUntilUnixMilliseconds)
    {
        if (lockedUntilUnixMilliseconds is not { } until)
        {
            return null;
        }

        var remaining = DateTimeOffset.FromUnixTimeMilliseconds(until) - _timeProvider.GetUtcNow();
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    /// <summary>
    /// Counts one failure in <paramref name="scope"/> and locks the scope once it reaches its threshold.
    /// Each scope fails soft on its own, so an outage in one never skips the other.
    /// </summary>
    /// <returns>
    /// The scope's new failure count (<see langword="null"/> when the store was unreachable) and the
    /// fault met, which the caller logs once.
    /// </returns>
    private async Task<(long? Count, Exception? Fault)> RecordFailureAsync(string email, LockoutScope scope, CancellationToken cancellationToken)
    {
        // Atomic in the counter store, so a burst of genuinely concurrent guesses counts every one,
        // and the window is fixed by the first failure: later failures never extend it.
        try
        {
            var newCount = await counterStore.IncrementAsync(
                scope.Attempts,
                TimeSpan.FromMinutes(_settings.FailedAttemptWindowMinutes),
                cancellationToken).ConfigureAwait(false);

            if (newCount >= scope.Threshold)
            {
                await LockAsync(email, scope, newCount, cancellationToken).ConfigureAwait(false);
            }

            return (newCount, null);
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            return (null, ex);
        }
    }

    private async Task LockAsync(string email, LockoutScope scope, long failureCount, CancellationToken cancellationToken)
    {
        var excessAttempts = (int)Math.Min(failureCount - scope.Threshold, int.MaxValue);

        // Clamp the shift exponent: C# masks int shift counts to 5 bits, so 1 << 31 is negative and
        // 1 << 32 wraps back to 1, silently shrinking (or negating) the lockout TTL for a sufficiently
        // persistent attacker. 1 << 30 already exceeds any permitted MaxLockoutSeconds (range caps at
        // 3600), so deep excess always lands on the cap.
        var lockoutSeconds = Math.Min(1 << Math.Min(excessAttempts, 30), _settings.MaxLockoutSeconds);
        var lockoutDuration = TimeSpan.FromSeconds(lockoutSeconds);

        // The marker first, so a cache that throws on the flag write still leaves a lockout. Reset
        // before the increment: a fixed-window counter keeps the first window, and this lockout's
        // length is the one that counts.
        await counterStore.ResetAsync(scope.Marker, cancellationToken).ConfigureAwait(false);
        await counterStore.IncrementAsync(scope.Marker, lockoutDuration, cancellationToken).ConfigureAwait(false);
        await cacheService.SetAsync(scope.Lockout, true, lockoutDuration, cancellationToken).ConfigureAwait(false);
        await cacheService.SetAsync(
            scope.LockoutUntil,
            _timeProvider.GetUtcNow().Add(lockoutDuration).ToUnixTimeMilliseconds(),
            lockoutDuration,
            cancellationToken).ConfigureAwait(false);

        // Only the attempt that first reaches the threshold logs the lockout Warning and counts it on
        // mmca.auth.lockout, so a credential-stuffing run that keeps guessing past it adds one lockout
        // line and one increment per locked scope.
        if (failureCount == scope.Threshold)
        {
            LogLockoutTripped(_logger, LogKeyHash(email), lockoutSeconds, scope.Name);
            Lockouts.Add(1, new KeyValuePair<string, object?>(LockoutScopeTag, scope.Name));
        }
    }

    /// <summary>Clears one scope, answering the fault met (logged once by the caller).</summary>
    private async Task<Exception?> ResetScopeAsync(LockoutScope scope, CancellationToken cancellationToken)
    {
        try
        {
            await counterStore.ResetAsync(scope.Attempts, cancellationToken).ConfigureAwait(false);
            await counterStore.ResetAsync(scope.Marker, cancellationToken).ConfigureAwait(false);
            await cacheService.RemoveAsync(scope.Lockout, cancellationToken).ConfigureAwait(false);
            await cacheService.RemoveAsync(scope.LockoutUntil, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (IsCacheOutage(ex, cancellationToken))
        {
            return ex;
        }
    }

    /// <summary>
    /// The account on the client's network. The account segment is <c>EmailIdentity.KeySegment</c>, so
    /// <c>User@x.com</c>, <c>user@x.com</c> and <c>" user@x.com "</c> share one counter, and a malformed
    /// address collapses its variants the same way.
    /// </summary>
    private LockoutScope NetworkScope(string email, string? clientIpAddress)
    {
        var account = EmailIdentity.KeySegment(email);
        var network = NetworkKeySegment(clientIpAddress);
        var suffix = network is null ? string.Empty : string.Concat(":net:", network);
        return new LockoutScope(
            NetworkScopeName,
            Attempts: TenantCacheKey.Scope(tenantContext, $"login:attempts:{account}{suffix}"),
            Lockout: TenantCacheKey.Scope(tenantContext, $"login:lockout:{account}{suffix}"),
            LockoutUntil: TenantCacheKey.Scope(tenantContext, $"login:lockout-until:{account}{suffix}"),
            Marker: TenantCacheKey.Scope(tenantContext, $"login:lockout-mark:{account}{suffix}"),
            Threshold: _settings.MaxFailedAttempts);
    }

    /// <summary>The account on every network: the per-account ceiling.</summary>
    private LockoutScope AccountScope(string email)
    {
        var account = EmailIdentity.KeySegment(email);
        return new LockoutScope(
            AccountScopeName,
            Attempts: TenantCacheKey.Scope(tenantContext, $"login:account-attempts:{account}"),
            Lockout: TenantCacheKey.Scope(tenantContext, $"login:account-lockout:{account}"),
            LockoutUntil: TenantCacheKey.Scope(tenantContext, $"login:account-lockout-until:{account}"),
            Marker: TenantCacheKey.Scope(tenantContext, $"login:account-lockout-mark:{account}"),
            Threshold: _settings.MaxFailedAttemptsPerAccount);
    }

    /// <summary>
    /// The hex SHA-256 of the client's network (IPv4 /24, IPv6 /64 through <see cref="ClientAddressKey"/>,
    /// an IPv4-mapped address as its IPv4 form), or <see langword="null"/> for a missing or unparseable
    /// address, which counts in the account's unknown-network bucket. Hashed for the reason
    /// <c>RegistrationKey</c> gives: a key travels further than the entry it names.
    /// </summary>
    internal static string? NetworkKeySegment(string? clientIpAddress)
    {
        if (string.IsNullOrWhiteSpace(clientIpAddress) || !IPAddress.TryParse(clientIpAddress.Trim(), out var address))
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        string network;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            address.TryWriteBytes(bytes, out _);
            bytes[3] = 0;
            network = string.Concat(new IPAddress(bytes).ToString(), "/24");
        }
        else
        {
            network = ClientAddressKey.For(address)!;
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(network)));
    }

    /// <summary>The four keys of one lockout scope and the failure count that locks it.</summary>
    private readonly record struct LockoutScope(
        string Name,
        string Attempts,
        string Lockout,
        string LockoutUntil,
        string Marker,
        int Threshold);
}
