using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Auth.Sessions;

/// <content>Signing one device out.</content>
public sealed partial class AuthSessionIssuer
{
    /// <inheritdoc />
    /// <remarks>
    /// The ownership check is the store query itself (<see cref="IRefreshSessionStore.FindByIdAsync"/>
    /// is scoped to the user), so another account's session id and an id that never existed produce
    /// the same <c>NotFound</c> and neither confirms the other user's session exists.
    /// <para>
    /// The revoke ends the sign-in, not only the row named
    /// (<see cref="IRefreshSessionStore.RevokeSignInAsync"/>): a device that renewed after the list was
    /// drawn, or while this call runs, is signed in through a successor of that row. A row rotated away
    /// is therefore not "already signed out" while its sign-in still has a live session.
    /// </para>
    /// <para>
    /// A session whose sign-in already ended writes nothing and answers <c>NotFound</c>
    /// (<c>Auth.SessionAlreadyRevoked</c>): the device list a user clicks through rendered it as live,
    /// so the client needs to know it was signed out earlier (a duplicate click, or a session the cap
    /// evicted between render and click) to say so instead of claiming this click signed it out. The
    /// session is the caller's own (the lookup above is user-scoped), so the answer reveals nothing
    /// about another account.
    /// </para>
    /// </remarks>
    public async Task<Result> RevokeSessionAsync(
        UserIdentifierType userId,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var session = await refreshSessions.FindByIdAsync(sessionId, userId, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return Result.Failure(Error.NotFoundError(
                "Auth.SessionNotFound",
                "The session was not found.",
                nameof(IAuthenticationService.RevokeSessionByIdAsync),
                nameof(RefreshSession)));
        }

        var alreadyEnded = session.IsRevoked
            && !string.Equals(session.ReasonRevoked, RefreshSession.ReasonRotated, StringComparison.Ordinal);
        if (alreadyEnded
            || !await refreshSessions
                .RevokeSignInAsync(session, timeProvider.GetUtcNow().UtcDateTime, cancellationToken)
                .ConfigureAwait(false))
        {
            return Result.Failure(Error.NotFoundError(
                "Auth.SessionAlreadyRevoked",
                "The session was already signed out.",
                nameof(IAuthenticationService.RevokeSessionByIdAsync),
                nameof(RefreshSession)));
        }

        return Result.Success();
    }
}
