using System.Globalization;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Users.UseCases.ChangePassword;

/// <summary>
/// The shared password-change workflow (ADR-032): verify the current password, hash the new one, let
/// the aggregate apply its own invariants, persist only on success.
/// </summary>
/// <remarks>
/// <para>
/// The command record is app-side (<typeparamref name="TCommand"/>): each app declares its own, and
/// the same type parameter flows through its auth controller base and command validator. The base
/// reads the command only through <see cref="IUserScopedCommand{TRequest}"/>, so it holds no
/// assumption about anything else the app's record implements.
/// </para>
/// <para>
/// <b>Session revocation is atomic with the password only on a single data source.</b> Sessions
/// are revoked only when the aggregate accepts the new password, and
/// <see cref="IPasswordChangeableUser"/> exposes no side-effect-free invariant check, so the user is
/// already mutated when the revoke is saved. The EF session store saves through the shared context
/// factory, which saves every cached context, so that save carries the new password too. When the
/// users and the refresh sessions share one data source this is a single atomic save. When they live
/// in different sources the factory saves them sequentially without a two-phase commit, so the
/// password can commit while the session save fails; such a host should keep the two together or
/// revoke again on its own retry path. (The reset workflow, which revokes unconditionally, revokes
/// before applying the password and has no such window.)
/// </para>
/// </remarks>
/// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
/// <typeparam name="TCommand">The app's change-password command record.</typeparam>
/// <param name="unitOfWork">The unit of work the user aggregate is loaded and saved through.</param>
/// <param name="passwordHasher">Verifies the current credential and derives the new one.</param>
/// <param name="logger">Logger for the change-password audit line.</param>
/// <param name="refreshSessions">
/// The refresh-session store. A successful change revokes every live session on the account
/// (ADR-097), so a stolen refresh chain cannot survive the remediation the user just performed.
/// </param>
/// <param name="loginProtection">
/// The failed-attempt counter and exponential lockout (ADR-029). A wrong current password counts
/// against the account, so the endpoint cannot be used as an unthrottled password oracle by anyone
/// holding a session. The counter is keyed <c>password-change:{userId}</c> rather than by email:
/// <see cref="IAuthUser"/> exposes no address, and a separate key keeps a change-password lockout
/// from locking the owner out of sign-in.
/// </param>
/// <param name="timeProvider">Optional clock used to stamp the revocation; defaults to the system clock.</param>
public abstract partial class ChangePasswordHandlerBase<TUser, TCommand>(
    IUnitOfWork unitOfWork,
    IPasswordHasher passwordHasher,
    ILogger logger,
    IRefreshSessionStore refreshSessions,
    ILoginProtectionService loginProtection,
    TimeProvider? timeProvider = null) : ICommandHandler<TCommand, Result>
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>, IPasswordChangeableUser
    where TCommand : IUserScopedCommand<ChangePasswordRequest>
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>The unit of work (exposed for app-level extensions).</summary>
    protected IUnitOfWork UnitOfWork => unitOfWork;

    /// <summary>
    /// The name reported as the <c>source</c> of any error this handler returns. Defaults to the
    /// runtime type name, so an app subclass named <c>ChangePasswordHandler</c> reports that name in
    /// the error payload.
    /// </summary>
    protected virtual string HandlerName => GetType().Name;

    /// <inheritdoc />
    public async Task<Result> HandleAsync(
        TCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var repository = unitOfWork.GetRepository<TUser, UserIdentifierType>();
        var user = await repository.GetByIdAsync(command.UserId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure(Error.NotFound.WithSource(HandlerName).WithTarget(typeof(TUser).Name));
        }

        // SECURITY: an account with no stored credential material (an external-OAuth account,
        // ADR-036) has no current password to prove, so it has no change-password path either.
        // Rejecting it before the verify keeps a credential-less row from ever being treated as one
        // whose "current password" can be satisfied.
        if (user.PasswordHash.Length == 0 || user.PasswordSalt.Length == 0)
        {
            return Result.Failure(
                Error.Unauthorized("Auth.InvalidCurrentPassword", "Current password is incorrect.", HandlerName));
        }

        var protectionKey = ProtectionKey(command.UserId);
        // Keyed by the signed-in user's id, not an address anyone can name, so no client address is
        // needed: the unknown-network bucket keeps this check's limit exactly as it was.
        var lockout = await loginProtection.CheckLockoutAsync(protectionKey, clientIpAddress: null, cancellationToken).ConfigureAwait(false);
        if (lockout.IsFailure)
        {
            return lockout;
        }

        if (!passwordHasher.VerifyPassword(command.Request.CurrentPassword, user.PasswordHash, user.PasswordSalt))
        {
            await loginProtection.IncrementFailedAttemptsAsync(protectionKey, clientIpAddress: null, cancellationToken).ConfigureAwait(false);
            return Result.Failure(
                Error.Unauthorized("Auth.InvalidCurrentPassword", "Current password is incorrect.", HandlerName));
        }

        await loginProtection.ResetFailedAttemptsAsync(protectionKey, clientIpAddress: null, cancellationToken).ConfigureAwait(false);

        var (newHash, newSalt) = passwordHasher.HashPassword(command.Request.NewPassword);
        var result = user.ChangePassword(newHash, newSalt);
        if (result.IsSuccess)
        {
            // Credential rotation evicts every live refresh session: an attacker holding a stolen
            // chain must not keep minting tokens through the exact remediation the user performed.
            // The revocation is persisted BEFORE the explicit password save (M240), so a revoke
            // failure throws here and the user can simply retry. That save also carries the already
            // mutated user (see the remarks: atomic only when sessions and users share a source).
            await RefreshSessionRevocation
                .RevokeAllAsync(refreshSessions, _timeProvider, command.UserId, cancellationToken)
                .ConfigureAwait(false);

            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            PasswordChanged(logger, command.UserId);
        }

        return result;
    }

    /// <summary>
    /// The failed-attempt counter key for one account: per account, and separate from the sign-in
    /// counter (which is keyed by email).
    /// </summary>
    /// <param name="userId">The account changing its password.</param>
    /// <returns>The counter key.</returns>
    private static string ProtectionKey(UserIdentifierType userId) =>
        $"password-change:{userId.ToString(CultureInfo.InvariantCulture)}";

    [LoggerMessage(Level = LogLevel.Information, Message = "User {UserId} password changed")]
    private static partial void PasswordChanged(ILogger logger, UserIdentifierType userId);
}
