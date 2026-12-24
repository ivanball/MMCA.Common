using System.Security.Claims;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Auth.Administration;

/// <summary>
/// The narrow surface <c>UsersAdminControllerBase</c> talks to: read, lock and re-role user
/// accounts. The consumer implements it over its own <c>User</c> aggregate. The roster itself is
/// listed through the app's generic paged entity endpoint, not through this service.
/// </summary>
/// <remarks>
/// <para>
/// A service rather than one command/query handler base per member, because every member here is one straight
/// translation of a request into the app's own store and none of them needs the decorator pipeline's
/// caching, transaction or validation behavior. The controller base gates access with
/// <c>[HasPermission]</c>, so the capability check happens at the transport boundary the way it does
/// for the rest of the API package's shipped controllers. Which accounts and roles the caller may touch
/// is decided here, from the actor each mutating member takes (<see cref="UserAdministrationRules"/>).
/// </para>
/// <para>
/// The DTO stays the app's own (<typeparamref name="TUserDto"/>): the fields an operator needs to see
/// on a user differ per app, and a framework-owned shape would either be too thin to use or would
/// force every app to carry fields it has no column for.
/// </para>
/// </remarks>
/// <typeparam name="TUserDto">The app's administration-facing user DTO.</typeparam>
public interface IUserAdministrationService<TUserDto>
{
    /// <summary>
    /// Returns one account, or a not-found failure.
    /// </summary>
    /// <param name="userId">The account to read.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The account.</returns>
    Task<Result<TUserDto>> GetAsync(UserIdentifierType userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Locks or unlocks an account.
    /// </summary>
    /// <remarks>
    /// Derive <see cref="UserAdministrationServiceBase{TUser, TUserDto}"/> rather than implementing this
    /// by hand: a lock must both refuse the account's already-issued access tokens (the soft-deleted
    /// user marker, written through <see cref="SoftDeletedUsers.ISoftDeletedUserMarkerWriter"/>) and
    /// revoke its live refresh sessions (<see cref="RefreshSessionRevocation.RevokeAllAsync"/> over
    /// <see cref="IRefreshSessionStore"/>), or the lock only takes effect when the current access token
    /// expires; an unlock clears the marker. The base does all three, and answers a lock whose marker
    /// did not reach the shared store with an <see cref="ErrorType.Unavailable"/> failure (the lock
    /// itself is saved) so the administrator retries it.
    /// </remarks>
    /// <param name="actor">Who is acting; never the account itself, and holding every permission its role grants.</param>
    /// <param name="userId">The account.</param>
    /// <param name="locked"><see langword="true"/> to lock, <see langword="false"/> to unlock.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A success result, or the app's failure.</returns>
    Task<Result> SetLockedAsync(
        ClaimsPrincipal actor,
        UserIdentifierType userId,
        bool locked,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the set of roles an account holds.
    /// </summary>
    /// <param name="actor">Who is acting; holds every permission of the old and the new role.</param>
    /// <param name="userId">The account.</param>
    /// <param name="roles">The complete set of roles the account should hold afterwards.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A success result, or the app's failure.</returns>
    Task<Result> SetRolesAsync(
        ClaimsPrincipal actor,
        UserIdentifierType userId,
        IReadOnlyList<string> roles,
        CancellationToken cancellationToken = default);
}
