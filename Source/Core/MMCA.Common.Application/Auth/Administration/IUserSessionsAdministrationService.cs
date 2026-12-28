using System.Linq.Expressions;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Application.Auth.Administration;

/// <summary>
/// The administrator's view of another account's signed-in devices: that user's live refresh sessions
/// (not revoked, not expired) and its sign-in history (<see cref="GetSignInsAsync"/>, ended sign-ins
/// included). Every member only reads, except <see cref="SignOutEverywhereAsync"/>, which is for an
/// administrative workflow that decided who may do it and has no endpoint of its own.
/// </summary>
public interface IUserSessionsAdministrationService
{
    /// <summary>
    /// Returns <paramref name="userId"/>'s live sessions, the most recently renewed first, each with the
    /// instant its device signed in and
    /// <see cref="RefreshSessionSummaryResponse.IsCurrent"/> false (an administrator is never on the
    /// viewed user's device). A user with no live sessions, or no such user, yields an empty list.
    /// </summary>
    /// <param name="userId">The account whose sessions to list.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The live sessions.</returns>
    Task<Result<IReadOnlyList<RefreshSessionSummaryResponse>>> GetSessionsAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns <paramref name="userId"/>'s sign-in history: one row per sign-in, ended ones included
    /// with how they ended, plus, when view-as is enabled, one view-as row per support grant on the
    /// account, merged newest first and capped together at the newest 50 rows, each with
    /// <see cref="SignInSummaryResponse.IsCurrent"/> false. View only, like the session list. A user
    /// with no retained sessions and no view-as grants, or no such user, yields an empty list.
    /// </summary>
    /// <param name="userId">The account whose sign-ins to list.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sign-ins.</returns>
    Task<Result<IReadOnlyList<SignInSummaryResponse>>> GetSignInsAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Builds a roster's "signed in" filter: a predicate over <typeparamref name="TUser"/> that holds
    /// for an account with at least one LIVE session (not revoked, not expired at the injected clock's
    /// now), or, with <paramref name="signedIn"/> false, for an account with none.
    /// </summary>
    /// <remarks>
    /// When the user entity and the refresh sessions resolve to the same physical data source the
    /// predicate carries the session query itself, so it runs as one subquery in the database, however
    /// many users are signed in. When they do not (a database-per-service host can split them) it
    /// carries a materialized id list instead, bounded at
    /// <see cref="UserSessionsAdministrationService.MaxSignedInUsersAcrossDataSources"/>; above that
    /// bound the filter fails with
    /// <see cref="UserSessionsAdministrationService.SignedInFilterTooLargeCode"/> rather than answer
    /// from a cut list.
    /// </remarks>
    /// <typeparam name="TUser">The user entity the predicate is applied to.</typeparam>
    /// <param name="signedIn"><see langword="true"/> for signed-in accounts, <see langword="false"/> for the rest.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The predicate, or a validation failure when the fallback list would exceed its bound.</returns>
    Task<Result<Expression<Func<TUser, bool>>>> GetSignedInFilterAsync<TUser>(
        bool signedIn,
        CancellationToken cancellationToken = default)
        where TUser : BaseEntity<UserIdentifierType>;

    /// <summary>
    /// Counts the LIVE sessions of each requested user in one store query, for a roster page's
    /// "signed in" column. A requested user with no live session is ABSENT from the result (never a
    /// zero entry), and an empty request answers empty without querying the store.
    /// </summary>
    /// <param name="userIds">The users to count (typically one page of a roster); duplicates count once.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The live-session count per user that has at least one.</returns>
    Task<Result<IReadOnlyDictionary<UserIdentifierType, int>>> CountLiveSessionsAsync(
        IReadOnlyCollection<UserIdentifierType> userIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends every session of the account, so no device renews its sign-in. An access token already issued
    /// works until it expires. Joins the caller's open transaction, and checks nothing about who asks.
    /// </summary>
    /// <param name="userId">The account to sign out.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes once the sessions are saved as revoked.</returns>
    Task SignOutEverywhereAsync(UserIdentifierType userId, CancellationToken cancellationToken = default);
}
