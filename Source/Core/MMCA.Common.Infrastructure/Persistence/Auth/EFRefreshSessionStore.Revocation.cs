using Microsoft.EntityFrameworkCore;
using MMCA.Common.Domain.Auth;

namespace MMCA.Common.Infrastructure.Persistence.Auth;

/// <content>Ending one sign-in of a user.</content>
internal sealed partial class EFRefreshSessionStore
{
    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// A conditional UPDATE, like the rotation claim it can race (<see cref="TryRotateAsync"/>), so the
    /// database decides: once this statement revokes the live row, a later rotation of that row
    /// affects none. The user is part of the predicate, and a null <c>SignInId</c> is never compared,
    /// so rows written before the column existed cannot match each other.
    /// </para>
    /// <para>
    /// The UPDATE repeats while the sign-in still has an un-revoked row. A rotation that commits while
    /// the statement waits on its row lock leaves the old row revoked and a successor the statement
    /// need not have seen, since it was inserted after the statement started. Each repeat needs
    /// another renewal to land in that moment, so the loop ends with the device's next pause.
    /// </para>
    /// </remarks>
    public async Task<bool> RevokeSignInAsync(
        RefreshSession session,
        DateTime revokedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        var unrevoked = session.SignInId is { } signInId
            ? Sessions.Where(s => s.UserId == session.UserId && s.SignInId == signInId && s.RevokedAt == null)
            : Sessions.Where(s => s.UserId == session.UserId && s.Id == session.Id && s.RevokedAt == null);

        var revoked = 0;
        do
        {
            revoked += await unrevoked
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(s => s.RevokedAt, revokedAt)
                        .SetProperty(s => s.ReasonRevoked, RefreshSession.ReasonSignedOut),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        while (await unrevoked.AnyAsync(cancellationToken).ConfigureAwait(false));

        return revoked > 0;
    }
}
