using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Application.Auth.Sessions;

/// <summary>
/// Reads the devices a user is signed in on: one entry per live session. Shared by the account
/// holder's own list (<see cref="AuthSessionIssuer.ListActiveAsync"/>) and the administrator's
/// (<c>UserSessionsAdministrationService.GetSessionsAsync</c>), so both show a device the same way.
/// </summary>
/// <remarks>
/// A renewal replaces the live session with a new one, so the live row's own instant is only the last
/// renewal. The instant an entry shows is therefore when its sign-in started, the earliest row the
/// store still keeps of it (<see cref="IRefreshSessionStore.GetSignInStartsAsync"/>), while its id and
/// expiry stay the live row's.
/// </remarks>
internal static class SignedInDevices
{
    /// <summary>
    /// Reads the un-revoked sessions the cap and family revocation use, and drops the expired ones in
    /// memory: the store returns expired-but-unrevoked rows on purpose (they still occupy a row against
    /// the table). The sign-in starts are one further read for all devices together, made only when a
    /// listed session is not the first of its sign-in.
    /// </summary>
    /// <param name="store">The session store.</param>
    /// <param name="userId">The user whose devices to read.</param>
    /// <param name="now">The UTC instant that decides which sessions are live.</param>
    /// <param name="currentSessionId">The caller's own session id, flagged in the result, or null.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The live sessions, the most recently renewed first.</returns>
    internal static async Task<IReadOnlyList<RefreshSessionSummaryResponse>> ReadAsync(
        IRefreshSessionStore store,
        UserIdentifierType userId,
        DateTime now,
        Guid? currentSessionId,
        CancellationToken cancellationToken)
    {
        var sessions = await store.GetUnrevokedByUserAsync(userId, cancellationToken).ConfigureAwait(false);
        var live = sessions
            .Where(s => s.UserId == userId && s.IsActiveAt(now))
            .OrderByDescending(s => s.CreatedAt)
            .ThenByDescending(s => s.Id)
            .ToList();

        // The first session of a sign-in carries its own id as the sign-in's, so it is the start itself.
        Guid[] renewed = [.. live.Where(s => s.SignInId is { } signIn && signIn != s.Id).Select(s => s.SignInId.GetValueOrDefault())];
        var starts = renewed.Length > 0
            ? await store.GetSignInStartsAsync(userId, renewed, cancellationToken).ConfigureAwait(false)
            : null;

        return
        [
            .. live.Select(s => new RefreshSessionSummaryResponse(
                s.Id,
                starts is not null && s.SignInId is { } signIn && starts.TryGetValue(signIn, out var startedAt) ? startedAt : s.CreatedAt,
                s.ExpiresAt,
                s.IpAddress,
                s.UserAgent,
                currentSessionId is { } current && s.Id == current,
                s.ToDeviceMetadata()))
        ];
    }
}
