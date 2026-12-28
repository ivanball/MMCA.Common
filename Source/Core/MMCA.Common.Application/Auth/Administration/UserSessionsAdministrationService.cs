using System.Linq.Expressions;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Application.Auth.Administration;

/// <summary>
/// Default <see cref="IUserSessionsAdministrationService"/> over <see cref="IRefreshSessionStore"/>
/// and <see cref="TimeProvider"/>.
/// </summary>
/// <param name="refreshSessions">The refresh session store.</param>
/// <param name="timeProvider">The clock that decides which sessions are still live.</param>
/// <param name="viewAsGrants">
/// The view-as grant store (ADR-137), read so the history shows each time support viewed the
/// account; optional, and an empty read while view-as is disabled.
/// </param>
public sealed class UserSessionsAdministrationService(
    IRefreshSessionStore refreshSessions,
    TimeProvider timeProvider,
    ViewAs.IViewAsGrantStore? viewAsGrants = null) : IUserSessionsAdministrationService
{
    /// <summary>
    /// The most signed-in accounts <see cref="GetSignedInFilterAsync{TUser}"/> carries as a
    /// materialized id list, used only when the user entity and the refresh sessions live in
    /// different data sources. Kept under SQL Server's 2100-parameter ceiling, so the list still
    /// translates should EF expand it into one parameter per id.
    /// </summary>
    public const int MaxSignedInUsersAcrossDataSources = 2000;

    /// <summary>The error code when the cross-source id list would exceed <see cref="MaxSignedInUsersAcrossDataSources"/>.</summary>
    public const string SignedInFilterTooLargeCode = "UserSessions.SignedInFilterTooLarge";
    /// <inheritdoc />
    /// <remarks>
    /// The same read the signed-in devices page makes (<see cref="SignedInDevices"/>), with no current
    /// session: an administrator is never on the viewed user's device. No user lookup is made, so an unknown user is an empty list rather than a 404:
    /// the endpoint reveals nothing about an account that <c>GET Admin/Users/{userId}</c> does not.
    /// </remarks>
    public async Task<Result<IReadOnlyList<RefreshSessionSummaryResponse>>> GetSessionsAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        var devices = await SignedInDevices.ReadAsync(
            refreshSessions,
            userId,
            timeProvider.GetUtcNow().UtcDateTime,
            currentSessionId: null,
            cancellationToken).ConfigureAwait(false);

        return Result.Success(devices);
    }

    /// <inheritdoc />
    public Task SignOutEverywhereAsync(UserIdentifierType userId, CancellationToken cancellationToken = default) =>
        RefreshSessionRevocation.RevokeAllAsync(refreshSessions, timeProvider, userId, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// The same store-aggregated read the account holder's own history uses (<see cref="SignInHistory"/>),
    /// with no current sign-in: an administrator is never on the viewed user's device.
    /// </remarks>
    public async Task<Result<IReadOnlyList<SignInSummaryResponse>>> GetSignInsAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        var signIns = await SignInHistory.ReadAsync(
            refreshSessions,
            userId,
            timeProvider.GetUtcNow().UtcDateTime,
            currentSessionId: null,
            cancellationToken,
            viewAsGrants).ConfigureAwait(false);

        return Result.Success(signIns);
    }

    /// <inheritdoc />
    public async Task<Result<Expression<Func<TUser, bool>>>> GetSignedInFilterAsync<TUser>(
        bool signedIn,
        CancellationToken cancellationToken = default)
        where TUser : BaseEntity<UserIdentifierType>
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var composed = refreshSessions.QueryUserIdsWithLiveSessions(typeof(TUser), now);
        if (composed is not null)
        {
            return Result.Success(signedIn
                ? (Expression<Func<TUser, bool>>)(user => composed.Contains(user.Id))
                : user => !composed.Contains(user.Id));
        }

        // One more than the bound is read, so a list that reaches it is known to be cut.
        var ids = await refreshSessions
            .GetUserIdsWithLiveSessionsAsync(now, MaxSignedInUsersAcrossDataSources + 1, cancellationToken)
            .ConfigureAwait(false);
        if (ids.Count > MaxSignedInUsersAcrossDataSources)
        {
            return Result.Failure<Expression<Func<TUser, bool>>>(Error.Validation(
                SignedInFilterTooLargeCode,
                "Too many accounts are signed in to filter by sign-in state here.",
                nameof(GetSignedInFilterAsync)));
        }

        List<UserIdentifierType> list = [.. ids];
        return Result.Success(signedIn
            ? (Expression<Func<TUser, bool>>)(user => list.Contains(user.Id))
            : user => !list.Contains(user.Id));
    }

    /// <inheritdoc />
    public async Task<Result<IReadOnlyDictionary<UserIdentifierType, int>>> CountLiveSessionsAsync(
        IReadOnlyCollection<UserIdentifierType> userIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userIds);

        if (userIds.Count == 0)
        {
            IReadOnlyDictionary<UserIdentifierType, int> none = new Dictionary<UserIdentifierType, int>();
            return Result.Success(none);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var counts = await refreshSessions.CountLiveSessionsByUserAsync(userIds, now, cancellationToken).ConfigureAwait(false);

        return Result.Success(counts);
    }
}
