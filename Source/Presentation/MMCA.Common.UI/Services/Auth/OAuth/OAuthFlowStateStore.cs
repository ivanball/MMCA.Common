using System.Security.Cryptography;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;

namespace MMCA.Common.UI.Services.Auth.OAuth;

/// <summary>
/// Binds an OAuth completion to the flow this client started.
/// <para>
/// SECURITY: the completion code the provider round trip hands back is a bearer value; whoever
/// redeems it first is signed in as the account it was minted for. Without a binding, an attacker
/// who completes the provider flow with their OWN account and then sends the victim the completion
/// link signs the victim's app in as the attacker, and everything the victim types next lands in
/// the attacker's account. This store writes a random per-attempt value before the challenge and
/// requires it back at the completion, so a code that arrives without a matching local attempt is
/// dropped instead of exchanged.
/// </para>
/// </summary>
/// <param name="store">Device-local storage; the value must survive a full redirect, so it is not in memory.</param>
/// <param name="timeProvider">Clock used to expire an abandoned attempt; defaults to the system clock.</param>
public sealed class OAuthFlowStateStore(ILocalCacheStore store, TimeProvider? timeProvider = null)
{
    /// <summary>The key the pending attempts are stored under.</summary>
    public const string StorageKey = "auth.oauth-flow";

    /// <summary>
    /// The most attempts kept at once: two tabs, or a retry click while the first provider tab is
    /// still open, each keep their own. The oldest is dropped past this.
    /// </summary>
    private const int MaxPendingAttempts = 5;

    /// <summary>
    /// How long a started attempt stays redeemable. Comfortably longer than a provider round trip
    /// and far shorter than a session, so an abandoned attempt cannot be revived days later.
    /// </summary>
    private static readonly TimeSpan AttemptLifetime = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Whether the binding can be enforced on this host. False only where no device-local storage
    /// exists at all (a host that registered neither the browser nor the native capability set);
    /// there nothing durable can be written across the redirect, so every completion is refused.
    /// </summary>
    public bool IsEnforced => store.IsAvailable;

    /// <summary>
    /// Starts an attempt: mints a random value, persists it, and returns it for the caller to send
    /// on the challenge URL. Returns <see langword="null"/> when the host has no durable storage.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">
    /// The store reported itself available but did not keep the attempt (storage full, site data
    /// blocked, private mode). The completion would then refuse the flow one redirect later with no
    /// diagnostic, so the failure is raised here, before the redirect, for the page to explain.
    /// </exception>
    public Task<string?> BeginAsync(CancellationToken cancellationToken = default) =>
        BeginCoreAsync(codeVerifier: null, cancellationToken);

    /// <summary>
    /// Starts an attempt as <see cref="BeginAsync"/> does, and keeps <paramref name="codeVerifier"/>
    /// with it: the proof-key verifier (RFC 7636) whose S256 challenge the caller sends on the
    /// challenge URL, read back at the completion through <see cref="FindCodeVerifierAsync"/> and
    /// presented at the code exchange. The native heads use it, since another app can receive their
    /// custom-scheme completion redirect.
    /// </summary>
    /// <param name="codeVerifier">The verifier the caller generated for this attempt.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The state value, or <see langword="null"/> when the host has no durable storage.</returns>
    /// <exception cref="InvalidOperationException">As for <see cref="BeginAsync"/>.</exception>
    public Task<string?> BeginWithCodeVerifierAsync(string codeVerifier, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
        return BeginCoreAsync(codeVerifier, cancellationToken);
    }

    /// <summary>
    /// The proof-key verifier kept with the live attempt <paramref name="returnedState"/> names, without
    /// consuming the attempt (<see cref="TryCompleteAsync"/> does that).
    /// </summary>
    /// <param name="returnedState">The state the completion redirect carried, if any.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The verifier, or <see langword="null"/> when no live attempt matches or it was started without one.</returns>
    public async Task<string?> FindCodeVerifierAsync(string? returnedState, CancellationToken cancellationToken = default)
    {
        if (!store.IsAvailable || string.IsNullOrEmpty(returnedState))
        {
            return null;
        }

        var live = await ReadLiveAttemptsAsync(_timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return live.Find(attempt => string.Equals(attempt.State, returnedState, StringComparison.Ordinal))?.CodeVerifier;
    }

    private async Task<string?> BeginCoreAsync(string? codeVerifier, CancellationToken cancellationToken)
    {
        if (!store.IsAvailable)
        {
            return null;
        }

        var state = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var now = _timeProvider.GetUtcNow();
        var live = await ReadLiveAttemptsAsync(now, cancellationToken).ConfigureAwait(false);
        List<PendingAttempt> attempts = [.. live.TakeLast(MaxPendingAttempts - 1), new PendingAttempt(state, now, codeVerifier)];
        await store.SetAsync(StorageKey, new PendingAttempts(attempts), cancellationToken).ConfigureAwait(false);

        // Read back: the browser store swallows a failed write, and an attempt that was never kept
        // cannot be completed.
        var persisted = await store.GetAsync<PendingAttempts>(StorageKey, cancellationToken).ConfigureAwait(false);
        if (persisted?.Attempts?.Any(attempt => string.Equals(attempt.State, state, StringComparison.Ordinal)) != true)
        {
            throw new InvalidOperationException(
                "Device-local storage accepted the OAuth attempt without persisting it (storage full, blocked, or private mode); the external sign-in cannot be bound to this client.");
        }

        return state;
    }

    /// <summary>
    /// Reports whether <paramref name="returnedState"/> may be exchanged, consuming the attempt it
    /// matches, so a value is good for exactly one completion. Only the matching attempt is removed:
    /// a stray or forged completion (a stale bookmark, a crafted link) is refused without consuming
    /// another tab's pending attempt, so the real callback that follows still completes. The redirect
    /// must carry the value back: an absent or empty <paramref name="returnedState"/> is refused,
    /// since every legitimate flow round-trips it. On a host with no device-local storage
    /// (<see cref="IsEnforced"/> is false) the completion cannot be bound to an attempt and is always
    /// refused.
    /// </summary>
    /// <param name="returnedState">The state the completion redirect carried, if any.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when the completion belongs to an attempt this client started.</returns>
    public async Task<bool> TryCompleteAsync(string? returnedState, CancellationToken cancellationToken = default)
    {
        if (!store.IsAvailable)
        {
            // Fail closed: with nowhere to keep the attempt, no completion can be shown to belong
            // to this client.
            return false;
        }

        var live = await ReadLiveAttemptsAsync(_timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);

        // An absent value is a completion this client did not start with (every legitimate flow
        // round-trips the state), and accepting it would let a pasted link bypass the binding by
        // omitting the parameter.
        var matched = string.IsNullOrEmpty(returnedState)
            ? -1
            : live.FindIndex(attempt => string.Equals(attempt.State, returnedState, StringComparison.Ordinal));
        if (matched >= 0)
        {
            live.RemoveAt(matched);
        }

        // Written back even without a match, so expired attempts are pruned.
        await WriteAttemptsAsync(live, cancellationToken).ConfigureAwait(false);
        return matched >= 0;
    }

    /// <summary>The stored attempts still inside <see cref="AttemptLifetime"/>, oldest first.</summary>
    private async Task<List<PendingAttempt>> ReadLiveAttemptsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stored = await store.GetAsync<PendingAttempts>(StorageKey, cancellationToken).ConfigureAwait(false);
        return [.. (stored?.Attempts ?? []).Where(attempt => attempt is not null && now - attempt.StartedAt <= AttemptLifetime)];
    }

    /// <summary>Stores <paramref name="attempts"/>, or removes the key when none is left.</summary>
    private Task WriteAttemptsAsync(List<PendingAttempt> attempts, CancellationToken cancellationToken) =>
        attempts.Count == 0
            ? store.RemoveAsync(StorageKey, cancellationToken)
            : store.SetAsync(StorageKey, new PendingAttempts(attempts), cancellationToken);

    private sealed record PendingAttempt(string State, DateTimeOffset StartedAt, string? CodeVerifier = null);

    private sealed record PendingAttempts(IReadOnlyList<PendingAttempt>? Attempts);
}
