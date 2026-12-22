using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Users.UseCases.ResetPassword;

/// <summary>
/// The shared complete-a-password-reset workflow: redeem the single-use token, hash the new
/// password, let the aggregate apply its own invariants, persist, then clear the account's lockout
/// so the user can log in immediately with the new credential.
/// </summary>
/// <remarks>
/// <para>
/// Every rejection collapses to one <c>Auth.InvalidResetToken</c> error: an unknown, expired,
/// mismatched or attempt-capped token and a vanished account are indistinguishable to the caller, so
/// the endpoint reveals nothing about which addresses hold accounts or which tokens exist.
/// </para>
/// <para>
/// The command record stays app-side (<typeparamref name="TCommand"/>), matching
/// <c>ChangePasswordHandlerBase</c>; the base reads it only through <see cref="ICommandWithRequest{TRequest}"/>.
/// </para>
/// </remarks>
/// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
/// <typeparam name="TCommand">The app's reset-password command record.</typeparam>
/// <param name="unitOfWork">The unit of work the user aggregate is loaded and saved through.</param>
/// <param name="passwordHasher">Derives the new credential material.</param>
/// <param name="tokenService">Redeems the single-use reset token.</param>
/// <param name="loginProtection">Clears the account's lockout after a successful reset.</param>
/// <param name="logger">Logger for the reset audit lines.</param>
/// <param name="refreshSessions">
/// The refresh-session store. A redeemed reset token revokes every live session on the account
/// (ADR-097), so the reset actually evicts whoever else was signed in. The revoke is saved before
/// the new password is applied, and stands even when the aggregate then rejects that password.
/// </param>
/// <param name="timeProvider">Optional clock used to stamp the revocation; defaults to the system clock.</param>
public abstract partial class ResetPasswordHandlerBase<TUser, TCommand>(
    IUnitOfWork unitOfWork,
    IPasswordHasher passwordHasher,
    IPasswordResetTokenService tokenService,
    ILoginProtectionService loginProtection,
    ILogger logger,
    IRefreshSessionStore refreshSessions,
    TimeProvider? timeProvider = null) : ICommandHandler<TCommand, Result>
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>, IPasswordChangeableUser
    where TCommand : ICommandWithRequest<ResetPasswordRequest>
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>The unit of work (exposed for app-level extensions).</summary>
    protected IUnitOfWork UnitOfWork => unitOfWork;

    /// <summary>
    /// The name reported as the <c>source</c> of any error this handler returns. Defaults to the
    /// runtime type name, so an app subclass keeping the <c>ResetPasswordHandler</c> name reports
    /// that name in the error payload.
    /// </summary>
    protected virtual string HandlerName => GetType().Name;

    /// <inheritdoc />
    public async Task<Result> HandleAsync(
        TCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var request = command.Request;

        // The token is consumed here, before the save, by design: leaving it live until the write
        // succeeds opens a replay window in which the same token can be redeemed twice. A token
        // burned by a later invariant failure costs the user one more reset request.
        var consumed = await tokenService
            .ValidateAndConsumeAsync(request.Email, request.Token, cancellationToken)
            .ConfigureAwait(false);
        if (consumed.IsFailure)
        {
            PasswordResetRejected(logger, "token rejected");
            return Result.Failure(InvalidToken());
        }

        var userId = consumed.Value;
        var repository = unitOfWork.GetRepository<TUser, UserIdentifierType>();
        var user = await repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            PasswordResetRejected(logger, "account no longer resolvable");
            return Result.Failure(InvalidToken());
        }

        // Credential rotation evicts every live refresh session: a reset is the remediation for a
        // suspected intruder, so the intruder's rotating chain has to die with the old password.
        // The revocation is persisted BEFORE the password is even applied (M240): the session
        // store's save goes through the shared context factory, which saves every cached context,
        // so a user already mutated here would ride along in that save. With the user still
        // unmodified, the revoke save carries only the sessions, and a failure between the two saves
        // can never leave a new password with the old sessions alive. Revoking on a reset is always
        // desirable, so it also stands when the new password then fails the aggregate's invariants.
        // A revoke failure throws here, so the password stays unchanged and the lockout stays as it
        // was. The token is already spent at that point (see above); a non-burning check would need a
        // token-service member that does not exist, so the user requests a new link.
        await RefreshSessionRevocation
            .RevokeAllAsync(refreshSessions, _timeProvider, userId, cancellationToken)
            .ConfigureAwait(false);

        var (newHash, newSalt) = passwordHasher.HashPassword(request.NewPassword);
        var result = user.ChangePassword(newHash, newSalt);
        if (result.IsFailure)
        {
            return result;
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Lift the lockouts this command can reach, for a user who reset the password because of one.
        // The command carries no client address: this clears the per-account ceiling and the
        // unknown-network bucket, and a per-network lockout simply expires (MaxLockoutSeconds at most).
        await loginProtection.ResetFailedAttemptsAsync(request.Email, clientIpAddress: null, cancellationToken).ConfigureAwait(false);

        PasswordResetCompleted(logger, userId);
        return result;
    }

    private Error InvalidToken() =>
        Error.Unauthorized(
            "Auth.InvalidResetToken",
            "The reset link is invalid or has expired. Please request a new one.",
            HandlerName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Password reset completed for user {UserId}")]
    private static partial void PasswordResetCompleted(ILogger logger, UserIdentifierType userId);

    // No address and no account id: the reset endpoints answer identically whether or not the
    // address exists, and the log must not become the enumeration oracle the responses are not.
    [LoggerMessage(Level = LogLevel.Information, Message = "Password reset request not actioned ({Reason})")]
    private static partial void PasswordResetRejected(ILogger logger, string reason);
}
