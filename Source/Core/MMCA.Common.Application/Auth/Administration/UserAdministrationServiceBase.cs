using System.Security.Claims;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Auth.SoftDeletedUsers;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Auth.Administration;

/// <summary>
/// The shared <see cref="IUserAdministrationService{TUserDto}"/> workflow over the app's own
/// <typeparamref name="TUser"/> aggregate (ADR-116): read one account, lock or unlock it, and move it
/// to another role. The app supplies only how its aggregate expresses a lock, a role and its DTO.
/// </summary>
/// <remarks>
/// <para>
/// <b>A lock takes effect at once, on every host.</b> Locking saves the account, writes the
/// soft-deleted user marker (<see cref="ISoftDeletedUserMarkerWriter"/>, ADR-047), so every host's
/// <c>SoftDeletedUserMiddleware</c> answers 401 to the access tokens the account already holds, and
/// then revokes its live refresh sessions, so no new access token is minted. Without the marker a
/// lock would leave each issued access token working until it expired. Unlocking an account that was
/// locked clears the marker, so a token minted after the unlock is not refused for the rest of the
/// marker's lifetime. An unlock that changed nothing leaves the marker alone: the same marker also
/// carries a revoked machine client's block on its service account (ADR-140), which a no-op unlock
/// must not lift.
/// </para>
/// <para>
/// <b>A failed marker write is surfaced, not swallowed.</b> The account change is already saved and
/// stays saved. The writer confirms the marker in the shared store (a two-level cache does not report
/// a failed shared-store write) and retries once; when it still fails, the lock logs a warning,
/// revokes the sessions anyway and answers <see cref="LockMarkerNotWrittenCode"/> (503), because the
/// account's access tokens keep working until they expire and the administrator must know to retry
/// the lock. The marker clear on an unlock stays best effort: a failed clear only keeps the unlocked
/// account's tokens refused until the marker expires, the safe direction.
/// </para>
/// <para>
/// <b>One role, not a set.</b> The contract takes a role list because an app may hold several; this
/// workflow serves an aggregate that stores exactly one, so a request carrying zero or two is a
/// validation failure (<see cref="CreateExactlyOneRoleError"/>) rather than something to silently
/// truncate. Assigning the role the account already holds is a no-op success: nothing is saved and
/// nothing is revoked, so re-submitting the same value does not sign the account out.
/// </para>
/// <para>
/// <b>A role change does not sign the account out.</b> A real change is saved and nothing else: the
/// live refresh sessions stay, because the refresh path re-reads the account and mints the successor
/// access token from the role stored NOW, so the next refresh already carries the new role. Revoking
/// them would not shorten the old role's life either, since an access token already issued keeps its
/// role claim until it expires (one access-token lifetime, the window ADR-020 accepts), and it would
/// force every promoted or demoted user to sign in again. A change that must take effect at once is a
/// lock, which writes the marker that refuses the issued access tokens.
/// </para>
/// </remarks>
/// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
/// <typeparam name="TUserDto">The app's administration-facing user DTO.</typeparam>
/// <param name="unitOfWork">Repository access to the user aggregate.</param>
/// <param name="refreshSessions">The account's refresh sessions, revoked on lock.</param>
/// <param name="timeProvider">Clock for the lock instant and the revocation instant.</param>
/// <param name="markerWriter">
/// Writes and clears the soft-deleted user marker that blocks the account's issued access tokens.
/// <c>AddApplication</c> registers it.
/// </param>
/// <param name="rules">What the actor may do to the account. <c>AddApplication</c> registers it.</param>
/// <param name="logger">Receives one line per administrative change and the marker-failure warnings.</param>
public abstract partial class UserAdministrationServiceBase<TUser, TUserDto>(
    IUnitOfWork unitOfWork,
    IRefreshSessionStore refreshSessions,
    TimeProvider timeProvider,
    ISoftDeletedUserMarkerWriter markerWriter,
    UserAdministrationRules rules,
    ILogger logger) : IUserAdministrationService<TUserDto>
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>
{
    /// <summary>
    /// Code of the 503 a lock answers when its deleted-or-locked marker did not reach the shared
    /// store: the lock is saved and the sessions revoked, but already-issued access tokens still work.
    /// </summary>
    public const string LockMarkerNotWrittenCode = "UserAdministration.LockMarkerNotWritten";

    /// <inheritdoc />
    public async Task<Result<TUserDto>> GetAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        var user = await unitOfWork
            .GetReadRepository<TUser, UserIdentifierType>()
            .GetByIdAsync(userId, cancellationToken)
            .ConfigureAwait(false);

        return user is null
            ? Result.Failure<TUserDto>(NotFound(nameof(GetAsync)))
            : Result.Success(MapToDto(user));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Refuses the actor's own account, loads the account (not found otherwise), refuses one whose role
    /// grants more than the actor holds, applies the state through <see cref="ApplyLockState"/>
    /// (whose failure is returned before anything is saved), saves, then on a lock writes the
    /// soft-deleted user marker and revokes the live refresh sessions; on an unlock of an account
    /// that was locked it clears the marker.
    /// <para>
    /// Locking an account that is already locked changes and saves nothing, but writes the marker and
    /// revokes the sessions again: it is how an administrator finishes a lock that answered
    /// <see cref="LockMarkerNotWrittenCode"/>.
    /// </para>
    /// </remarks>
    public async Task<Result> SetLockedAsync(
        ClaimsPrincipal actor,
        UserIdentifierType userId,
        bool locked,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);

        var ownAccount = UserAdministrationRules.CheckNotOwnAccount(actor, userId);
        if (ownAccount.IsFailure)
        {
            return ownAccount;
        }

        var user = await unitOfWork
            .GetRepository<TUser, UserIdentifierType>()
            .GetByIdAsync(userId, cancellationToken)
            .ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure(NotFound(nameof(SetLockedAsync)));
        }

        var ceiling = rules.CheckPrivilegeCeiling(actor, GetRole(user));
        if (ceiling.IsFailure)
        {
            return ceiling;
        }

        var wasLocked = IsLocked(user);

        if (!(locked && wasLocked))
        {
            var applied = ApplyLockState(user, locked, timeProvider.GetUtcNow().UtcDateTime);
            if (applied.IsFailure)
            {
                return applied;
            }

            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (locked)
        {
            // The marker first: it is what refuses the access tokens already issued, and the session
            // revocation below only stops new ones being minted.
            var markerWritten = await WriteMarkerAsync(userId, cancellationToken).ConfigureAwait(false);
            await RefreshSessionRevocation.RevokeAllAsync(refreshSessions, timeProvider, userId, cancellationToken)
                .ConfigureAwait(false);

            if (!markerWritten)
            {
                LogLockChanged(logger, userId, locked);
                return Result.Failure(LockMarkerNotWritten());
            }
        }
        else if (wasLocked)
        {
            await ClearMarkerAsync(userId, cancellationToken).ConfigureAwait(false);
        }

        LogLockChanged(logger, userId, locked);
        return Result.Success();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Refuses the actor's own account and anything but exactly one role
    /// (<see cref="CreateExactlyOneRoleError"/>), loads the account, and applies the
    /// <see cref="UserAdministrationRules"/> to the requested role and to the one the account holds. An
    /// invalid role (<see cref="ValidateRequestedRole"/>) is named ahead of a missing account. It then
    /// applies the role (<see cref="ApplyRole"/>), and returns success with nothing saved when the stored
    /// role (<see cref="GetRole"/>) did not change. A change is saved; the live refresh sessions are left
    /// alone, since the next refresh mints from the new role.
    /// </remarks>
    public async Task<Result> SetRolesAsync(
        ClaimsPrincipal actor,
        UserIdentifierType userId,
        IReadOnlyList<string> roles,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);

        var ownAccount = UserAdministrationRules.CheckNotOwnAccount(actor, userId);
        if (ownAccount.IsFailure)
        {
            return ownAccount;
        }

        if (roles is not [var requestedRole])
        {
            return Result.Failure(CreateExactlyOneRoleError());
        }

        var user = await unitOfWork
            .GetRepository<TUser, UserIdentifierType>()
            .GetByIdAsync(userId, cancellationToken)
            .ConfigureAwait(false);

        var allowed = await CheckRoleChangeAsync(actor, userId, user, requestedRole, cancellationToken).ConfigureAwait(false);
        if (allowed.IsFailure)
        {
            return allowed;
        }

        var validation = ValidateRequestedRole(requestedRole);
        if (validation.IsFailure)
        {
            return validation;
        }

        if (user is null)
        {
            return Result.Failure(NotFound(nameof(SetRolesAsync)));
        }

        var previousRole = GetRole(user);

        var changed = ApplyRole(user, requestedRole);
        if (changed.IsFailure)
        {
            return changed;
        }

        var newRole = GetRole(user);
        if (string.Equals(previousRole, newRole, StringComparison.Ordinal))
        {
            // Already holds it: nothing to write.
            return Result.Success();
        }

        // Saved only: the sessions stay live. The refresh path re-reads the account and mints from the
        // stored role, so the next refresh carries the new one without a fresh sign-in.
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        LogRoleChanged(logger, userId, previousRole, newRole);
        return Result.Success();
    }

    /// <summary>Maps the account to the app's administration DTO.</summary>
    /// <param name="user">The account read by <see cref="GetAsync"/>.</param>
    /// <returns>The DTO.</returns>
    protected abstract TUserDto MapToDto(TUser user);

    /// <summary>
    /// Whether the account is locked now. Read before <see cref="ApplyLockState"/>, so an unlock
    /// clears the soft-deleted user marker only when it actually lifted a lock.
    /// </summary>
    /// <param name="user">The tracked account.</param>
    /// <returns><see langword="true"/> when the account is locked.</returns>
    protected abstract bool IsLocked(TUser user);

    /// <summary>
    /// Applies the lock state to the tracked account. A failure is returned to the caller as is,
    /// before anything is saved.
    /// </summary>
    /// <param name="user">The tracked account.</param>
    /// <param name="locked"><see langword="true"/> to lock, <see langword="false"/> to unlock.</param>
    /// <param name="utcNow">The instant of the change, for an aggregate that records when a lock began.</param>
    /// <returns>A success result, or the aggregate's refusal.</returns>
    protected abstract Result ApplyLockState(TUser user, bool locked, DateTime utcNow);

    /// <summary>The role the account holds, compared ordinally before and after <see cref="ApplyRole"/>.</summary>
    /// <param name="user">The tracked account.</param>
    /// <returns>The stored role.</returns>
    protected abstract string GetRole(TUser user);

    /// <summary>
    /// Applies the requested role to the tracked account. A failure is returned to the caller as is,
    /// before anything is saved.
    /// </summary>
    /// <param name="user">The tracked account.</param>
    /// <param name="role">The one requested role, as sent.</param>
    /// <returns>A success result, or the aggregate's refusal.</returns>
    protected abstract Result ApplyRole(TUser user, string role);

    /// <summary>
    /// Validates the requested role (default: accepted, leaving the check to <see cref="ApplyRole"/>). Override it when an unknown role must be refused ahead of
    /// the not-found answer; the failure's errors are returned to the caller.
    /// </summary>
    /// <param name="role">The one requested role, as sent.</param>
    /// <returns>A success result, or the refusal.</returns>
    protected virtual Result ValidateRequestedRole(string role) => Result.Success();

    /// <summary>
    /// The failure returned when the request names zero roles or more than one, checked before
    /// anything else (typically a validation error with source <c>SetRolesAsync</c>).
    /// </summary>
    /// <returns>The app's error.</returns>
    /// <remarks>
    /// The app owns the whole error, code included, rather than only its wording: the API's error
    /// localizer (ADR-027) keys its text by code, so a code the framework emitted would take the
    /// framework's translation and replace the app's message at the HTTP edge.
    /// </remarks>
    protected abstract Error CreateExactlyOneRoleError();

    private static Error NotFound(string source) =>
        Error.NotFound.WithSource(source).WithTarget(typeof(TUser).Name);

    /// <summary>
    /// The answer to a lock whose marker did not reach the shared store: the lock is saved and the
    /// sessions are revoked, but the access tokens the account already holds keep working until they
    /// expire. A 503 (not a success) so the administrator learns it and retries the lock, which
    /// re-writes the marker.
    /// </summary>
    private static Error LockMarkerNotWritten() =>
        Error.Unavailable(
            LockMarkerNotWrittenCode,
            "The account is locked and signed out, but its current access tokens could not be revoked. Try locking it again.",
            nameof(SetLockedAsync));

    // A missing account has no role to protect and no second factor to ask for: the caller answers
    // with the invalid role or the missing account.
    private async Task<Result> CheckRoleChangeAsync(
        ClaimsPrincipal actor,
        UserIdentifierType userId,
        TUser? user,
        string requestedRole,
        CancellationToken cancellationToken)
    {
        var requested = rules.CheckPrivilegeCeiling(actor, requestedRole);
        if (requested.IsFailure || user is null)
        {
            return requested;
        }

        var held = rules.CheckPrivilegeCeiling(actor, GetRole(user));

        return held.IsFailure
            ? held
            : await rules.CheckSecondFactorAsync(userId, requestedRole, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> WriteMarkerAsync(UserIdentifierType userId, CancellationToken cancellationToken)
    {
        try
        {
            await markerWriter.MarkDeletedAsync(userId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The lock is saved, so the save is not undone; the caller surfaces the failed marker.
            LogMarkerWriteFailed(logger, userId, ex);
            return false;
        }
    }

    private async Task ClearMarkerAsync(UserIdentifierType userId, CancellationToken cancellationToken)
    {
        try
        {
            await markerWriter.ClearMarkerAsync(userId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The unlock is saved: a cache fault must not report it as failed.
            LogMarkerClearFailed(logger, userId, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "User {UserId} lock state set to {Locked} by an administrator")]
    private static partial void LogLockChanged(ILogger logger, UserIdentifierType userId, bool locked);

    [LoggerMessage(Level = LogLevel.Information, Message = "User {UserId} role changed from {PreviousRole} to {NewRole} by an administrator")]
    private static partial void LogRoleChanged(ILogger logger, UserIdentifierType userId, string previousRole, string newRole);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not write the lock marker for user {UserId}; the account's already-issued access tokens keep working until they expire")]
    private static partial void LogMarkerWriteFailed(ILogger logger, UserIdentifierType userId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not clear the lock marker for user {UserId}; the unlocked account's access tokens are refused until the marker expires")]
    private static partial void LogMarkerClearFailed(ILogger logger, UserIdentifierType userId, Exception exception);
}
