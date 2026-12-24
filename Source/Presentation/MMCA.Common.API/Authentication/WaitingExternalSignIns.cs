using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.API.Authentication;

/// <summary>
/// One external sign-in that waits for the second-factor code of its account.
/// </summary>
/// <param name="Identity">Who the provider vouched for.</param>
/// <param name="ExpiresAt">When the wait ends. Set once: counting a wrong code never moves it.</param>
/// <param name="WrongCodes">The wrong codes presented so far.</param>
internal sealed record WaitingExternalSignIn(ExternalIdentity Identity, DateTimeOffset ExpiresAt, int WrongCodes);

/// <summary>
/// The external sign-ins whose account asked for a second-factor code. The provider's part is done, so
/// the identity waits here, on the server, under the key of the single-use exchange code; the client
/// holds that code only. A wait lasts <see cref="Lifetime"/> and at most <see cref="MaxWrongCodes"/>
/// wrong codes, and one right code spends it.
/// </summary>
/// <remarks>
/// <see cref="RedeemAsync"/> reads, counts and removes, so the caller holds the redeem lock of the
/// exchange code around it. The key already carries the proof-key challenge, so a call that cannot
/// prove the flow finds nothing here and uses up no try.
/// </remarks>
/// <param name="cache">The shared store the waiting sign-ins are kept in.</param>
/// <param name="clock">The clock the wait is measured on.</param>
internal sealed class WaitingExternalSignIns(ICacheService cache, TimeProvider clock)
{
    /// <summary>The wrong code that ends the wait.</summary>
    internal const int MaxWrongCodes = 5;

    // Put before the whole key of the exchange code, so it can never equal the key of a token pair.
    private const string KeyPrefix = "oauth-second-factor:";

    /// <summary>How long a sign-in waits for its code.</summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether a refusal says that the account needs a second-factor code and nothing else is wrong.
    /// </summary>
    /// <param name="errors">The errors of the refused sign-in.</param>
    /// <returns><see langword="true"/> when the sign-in may wait for a code.</returns>
    internal static bool IsCodeRequired(IReadOnlyList<Error> errors) =>
        errors is [{ Code: TwoFactorErrors.TwoFactorRequiredCode }];

    /// <summary>Starts the wait.</summary>
    /// <param name="exchangeKey">The cache key of the exchange code.</param>
    /// <param name="identity">Who the provider vouched for.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    internal Task StartAsync(string exchangeKey, ExternalIdentity identity, CancellationToken cancellationToken) =>
        cache.SetAsync(
            KeyPrefix + exchangeKey,
            new WaitingExternalSignIn(identity, clock.GetUtcNow() + Lifetime, WrongCodes: 0),
            Lifetime,
            cancellationToken);

    /// <summary>
    /// Presents a code for a waiting sign-in. The caller holds the redeem lock of the exchange code.
    /// </summary>
    /// <param name="exchangeKey">The cache key of the exchange code.</param>
    /// <param name="twoFactorCode">The code the user typed, or blank when none was asked for yet.</param>
    /// <param name="signIn">Signs the identity in with the code.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The answer of the sign-in, or <see langword="null"/> when nothing waits under the key: it was never
    /// there, it is spent, or its time or its tries ran out.
    /// </returns>
    internal async Task<Result<AuthenticationResponse>?> RedeemAsync(
        string exchangeKey,
        string? twoFactorCode,
        Func<ExternalIdentity, string, Task<Result<AuthenticationResponse>>> signIn,
        CancellationToken cancellationToken)
    {
        // From the shared store: another replica may have spent it or counted a wrong code.
        var key = KeyPrefix + exchangeKey;
        var waiting = await cache.GetFromSharedStoreAsync<WaitingExternalSignIn>(key, cancellationToken).ConfigureAwait(false);
        if (waiting is null || waiting.ExpiresAt <= clock.GetUtcNow())
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(twoFactorCode))
        {
            return Result.Failure<AuthenticationResponse>(TwoFactorErrors.TwoFactorRequired(nameof(RedeemAsync)));
        }

        // An exception leaves the entry in place, so the user can try again.
        var result = await signIn(waiting.Identity, twoFactorCode).ConfigureAwait(false);

        // The account has answered, so a caller that hangs up now must not escape the count or the burn:
        // neither write takes the request's token. The tokens are returned only once the entry is gone.
        if (result.IsSuccess || EndsTheWait(result.Errors))
        {
            await cache.RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
        else if (IsWrongCode(result.Errors))
        {
            await CountWrongCodeAsync(key, waiting).ConfigureAwait(false);
        }

        return result;
    }

    private static bool IsWrongCode(IReadOnlyList<Error> errors) =>
        errors.Any(static e => string.Equals(e.Code, TwoFactorErrors.TwoFactorInvalidCode, StringComparison.Ordinal));

    /// <summary>
    /// Whether a refusal leaves nothing to try again. A missing or wrong code, a lockout and a fault of the
    /// server do; any other refusal is about the account, and no code changes it.
    /// </summary>
    private static bool EndsTheWait(IReadOnlyList<Error> errors) =>
        !IsWrongCode(errors)
        && !IsCodeRequired(errors)
        && ErrorTypeSeverity.MostSevere(errors).Type
            is not (ErrorType.TooManyRequests or ErrorType.Unexpected or ErrorType.Unavailable);

    // Rewrites the entry for the time it has left, so a wrong code never renews the wait.
    private Task CountWrongCodeAsync(string key, WaitingExternalSignIn waiting)
    {
        var wrongCodes = waiting.WrongCodes + 1;
        var timeLeft = waiting.ExpiresAt - clock.GetUtcNow();
        return wrongCodes >= MaxWrongCodes || timeLeft <= TimeSpan.Zero
            ? cache.RemoveAsync(key, CancellationToken.None)
            : cache.SetAsync(key, waiting with { WrongCodes = wrongCodes }, timeLeft, CancellationToken.None);
    }
}
