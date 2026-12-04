using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.EmailConfirmation;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Users.UseCases.EmailConfirmation;

/// <summary>
/// The shared complete-an-email-confirmation workflow: check the single-use token, require proof of
/// the account for an account that holds a password, spend the token, let the aggregate mark itself
/// confirmed, and persist.
/// </summary>
/// <remarks>
/// <para>
/// Every token rejection collapses to one <c>Authentication.InvalidConfirmationToken</c> error: an
/// unknown, expired, mismatched or attempt-capped token and a vanished account are indistinguishable
/// to the caller, so the endpoint reveals nothing about which addresses hold accounts or which tokens
/// exist.
/// </para>
/// <para>
/// <b>The link proves the mailbox, not the account.</b> Anyone can open an account under an address
/// they do not read, so when the unconfirmed account holds a password credential the token alone
/// confirms nothing. The confirmation completes only when the caller ALSO
/// <list type="bullet">
///   <item>is signed in as that same account (the request principal's user id), or</item>
///   <item>supplies <see cref="ConfirmEmailRequest.CurrentPassword"/> and it verifies, under the same
///     lockout accounting a password sign-in uses: a locked account is refused, a wrong password
///     counts as a failed attempt and a right one clears the count, or</item>
///   <item>supplies <see cref="ConfirmEmailRequest.NewPassword"/>: the mailbox owner claims the
///     account. Every refresh session is revoked, any enrolled second factor is removed, the new
///     password replaces the old one, and the address is confirmed.</item>
/// </list>
/// Otherwise the answer is <see cref="EmailConfirmationErrors.PasswordRequiredCode"/> and NOTHING
/// changes: the token stays redeemable, so the page can ask for one of the two passwords and post
/// again. An account with no password credential (an external-login or link-only account) is
/// confirmed by the token alone.
/// </para>
/// <para>
/// The token is checked first without being spent, and spent only once the request will complete,
/// BEFORE anything is saved, matching <c>ResetPasswordHandlerBase</c>: leaving it live until the
/// write succeeds opens a replay window in which the same token redeems twice, and a token burned by
/// a later invariant failure costs the user one more confirmation email. The aggregate's
/// <c>ConfirmEmail</c> transition, and whatever it raises, runs only on a completing request.
/// </para>
/// </remarks>
/// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
/// <typeparam name="TCommand">The app's confirm-email command record.</typeparam>
/// <param name="unitOfWork">The unit of work the user aggregate is loaded and saved through.</param>
/// <param name="tokenService">Checks and redeems the single-use confirmation token.</param>
/// <param name="logger">Logger for the confirmation audit lines.</param>
/// <param name="passwordHasher">Verifies a current password and derives a new one.</param>
/// <param name="loginProtection">The sign-in lockout the current-password proof is counted against.</param>
/// <param name="refreshSessions">The refresh-session store a new-password claim revokes every session in.</param>
/// <param name="currentUser">The request principal, for the signed-in-as-the-account proof.</param>
/// <param name="twoFactorStore">
/// The two-factor store a new-password claim removes an enrolled second factor through, or
/// <see langword="null"/> on a host that has not adopted two-factor authentication.
/// </param>
public abstract partial class ConfirmEmailHandlerBase<TUser, TCommand>(
    IUnitOfWork unitOfWork,
    IEmailConfirmationTokenService tokenService,
    ILogger logger,
    IPasswordHasher passwordHasher,
    ILoginProtectionService loginProtection,
    IRefreshSessionStore refreshSessions,
    ICurrentUserService currentUser,
    ITwoFactorStore? twoFactorStore = null) : ICommandHandler<TCommand, Result>
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>, IEmailConfirmableUser
    where TCommand : ICommandWithRequest<ConfirmEmailRequest>
{
    /// <summary>How the caller proved the account on a completing request.</summary>
    private enum AccountProof
    {
        /// <summary>The account holds no password credential, so the token is the whole proof.</summary>
        NoPassword,

        /// <summary>The caller is signed in as the account.</summary>
        SignedInAsAccount,

        /// <summary>The caller supplied the account's current password.</summary>
        CurrentPassword,

        /// <summary>The caller claimed the account with a new password.</summary>
        NewPassword,
    }

    /// <summary>The unit of work (exposed for app-level extensions).</summary>
    protected IUnitOfWork UnitOfWork => unitOfWork;

    /// <summary>
    /// The name reported as the <c>source</c> of any error this handler returns. Defaults to the
    /// runtime type name.
    /// </summary>
    protected virtual string HandlerName => GetType().Name;

    /// <inheritdoc />
    public async Task<Result> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var request = command.Request;

        // Checked, not spent: a request that ends in PasswordRequired, a wrong password or a lockout
        // must leave the token redeemable. A wrong token still counts against the attempt cap.
        var validated = await tokenService
            .ValidateAsync(request.Email, request.Token, cancellationToken)
            .ConfigureAwait(false);
        if (validated.IsFailure)
        {
            EmailConfirmationRejected(logger, "token rejected");
            return Result.Failure(EmailConfirmationErrors.InvalidToken(HandlerName));
        }

        var userId = validated.Value;
        var repository = unitOfWork.GetRepository<TUser, UserIdentifierType>();
        var user = await repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            EmailConfirmationRejected(logger, "account no longer resolvable");
            return Result.Failure(EmailConfirmationErrors.InvalidToken(HandlerName));
        }

        // Already confirmed is a success that writes nothing: the caller's request is satisfied. This
        // covers a second, different token for an address already confirmed, and two concurrent
        // redemptions of one link (a double tap: redemption takes no lock, so both can pass the token
        // check). A sequential re-open of a link that already succeeded does NOT reach here: the first
        // redemption spent the token, so the repeat is refused above as an invalid token.
        if (user.IsEmailConfirmed)
        {
            var spent = await SpendTokenAsync(request, userId, cancellationToken).ConfigureAwait(false);
            if (spent.IsSuccess)
            {
                EmailConfirmed(logger, userId);
            }

            return spent;
        }

        var proof = await ProveAccountAsync(user, request, cancellationToken).ConfigureAwait(false);
        return proof.TryGetValue(out var accountProof)
            ? await CompleteAsync(user, request, accountProof, cancellationToken).ConfigureAwait(false)
            : Result.Failure(proof.Errors);
    }

    /// <summary>
    /// Completes a proved confirmation: spends the token, applies the claim or the plain confirmation,
    /// saves, and clears the lockout counter a proved password ends.
    /// </summary>
    /// <param name="user">The tracked, unconfirmed account.</param>
    /// <param name="request">The confirm request.</param>
    /// <param name="accountProof">How the caller proved the account.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A success result, or the first failure.</returns>
    private async Task<Result> CompleteAsync(
        TUser user,
        ConfirmEmailRequest request,
        AccountProof accountProof,
        CancellationToken cancellationToken)
    {
        var userId = user.Id;
        var consumed = await SpendTokenAsync(request, userId, cancellationToken).ConfigureAwait(false);
        if (consumed.IsFailure)
        {
            return consumed;
        }

        var completed = accountProof == AccountProof.NewPassword
            ? await ClaimWithNewPasswordAsync(user, request, cancellationToken).ConfigureAwait(false)
            : user.ConfirmEmail();
        if (completed.IsFailure)
        {
            return completed;
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // A proved password (or a new one) ends any lockout the account was in, as a sign-in does.
        if (accountProof is AccountProof.CurrentPassword or AccountProof.NewPassword)
        {
            await loginProtection.ResetFailedAttemptsAsync(request.Email, cancellationToken).ConfigureAwait(false);
        }

        EmailConfirmedWithProof(logger, userId, accountProof);
        return completed;
    }

    /// <summary>
    /// Decides how the caller proved the account, without changing anything but the lockout counter.
    /// </summary>
    /// <param name="user">The tracked, unconfirmed account.</param>
    /// <param name="request">The confirm request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The proof, or the refusal (password required, wrong password, locked out).</returns>
    private async Task<Result<AccountProof>> ProveAccountAsync(
        TUser user,
        ConfirmEmailRequest request,
        CancellationToken cancellationToken)
    {
        if (user is not IAuthUser authUser || !PasswordCredential.IsStored(authUser))
        {
            return Result.Success(AccountProof.NoPassword);
        }

        if (currentUser.UserId is { } callerId && EqualityComparer<UserIdentifierType>.Default.Equals(callerId, user.Id))
        {
            return Result.Success(AccountProof.SignedInAsAccount);
        }

        if (!string.IsNullOrEmpty(request.CurrentPassword))
        {
            return await VerifyCurrentPasswordAsync(authUser, request, cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(request.NewPassword))
        {
            if (user is IPasswordChangeableUser)
            {
                return Result.Success(AccountProof.NewPassword);
            }

            // Logged only after the token was checked, so the account id reveals nothing the caller
            // did not prove.
            PasswordNotChangeable(logger, user.Id);
        }

        PasswordProofRequired(logger, user.Id);
        return Result.Failure<AccountProof>(EmailConfirmationErrors.PasswordRequired(HandlerName));
    }

    /// <summary>
    /// Verifies the supplied current password exactly as a password sign-in does: a locked account is
    /// refused before the check, and a wrong password counts as a failed attempt.
    /// </summary>
    /// <param name="authUser">The account's credential material.</param>
    /// <param name="request">The confirm request (the address keys the lockout counter).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The current-password proof, the lockout refusal, or <c>Auth.InvalidCredentials</c>.</returns>
    private async Task<Result<AccountProof>> VerifyCurrentPasswordAsync(
        IAuthUser authUser,
        ConfirmEmailRequest request,
        CancellationToken cancellationToken)
    {
        var lockout = await loginProtection.CheckLockoutAsync(request.Email, cancellationToken).ConfigureAwait(false);
        if (lockout.IsFailure)
        {
            return Result.Failure<AccountProof>(lockout.Errors);
        }

        if (passwordHasher.VerifyPassword(request.CurrentPassword!, authUser.PasswordHash, authUser.PasswordSalt))
        {
            return Result.Success(AccountProof.CurrentPassword);
        }

        await loginProtection.IncrementFailedAttemptsAsync(request.Email, cancellationToken).ConfigureAwait(false);
        return Result.Failure<AccountProof>(
            Error.Unauthorized("Auth.InvalidCredentials", "The password is incorrect.", HandlerName));
    }

    /// <summary>
    /// The mailbox owner claims the account: every refresh session is revoked (its own save, before the
    /// account changes, the <c>ResetPasswordHandlerBase</c> order), any enrolled second factor is
    /// removed (its own save), then the new password and the confirmation are applied to the tracked
    /// account for the caller's save.
    /// </summary>
    /// <param name="user">The tracked, unconfirmed account (an <see cref="IPasswordChangeableUser"/>).</param>
    /// <param name="request">The confirm request carrying the new password.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A success result, or the first failure (nothing further applied).</returns>
    private async Task<Result> ClaimWithNewPasswordAsync(
        TUser user,
        ConfirmEmailRequest request,
        CancellationToken cancellationToken)
    {
        await RefreshSessionRevocation
            .RevokeAllAsync(refreshSessions, timeProvider: null, user.Id, cancellationToken)
            .ConfigureAwait(false);

        if (twoFactorStore is not null)
        {
            var state = await twoFactorStore.GetAsync(user.Id, cancellationToken).ConfigureAwait(false);
            if (state is not null && (state.IsTwoFactorEnabled || state.TwoFactorSecret is not null))
            {
                var disabled = await twoFactorStore.DisableAsync(user.Id, cancellationToken).ConfigureAwait(false);
                if (disabled.IsFailure)
                {
                    return disabled;
                }
            }
        }

        var (newHash, newSalt) = passwordHasher.HashPassword(request.NewPassword!);
        var changed = ((IPasswordChangeableUser)user).ChangePassword(newHash, newSalt);
        if (changed.IsFailure)
        {
            return changed;
        }

        var confirmed = user.ConfirmEmail();
        if (confirmed.IsSuccess)
        {
            AccountClaimed(logger, user.Id);
        }

        return confirmed;
    }

    /// <summary>
    /// Spends the token. A token that was replaced or spent since the check, or that now resolves to a
    /// different account, is answered with the generic invalid-token error.
    /// </summary>
    /// <param name="request">The confirm request.</param>
    /// <param name="userId">The account the check resolved the token to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A success result, or the invalid-token error.</returns>
    private async Task<Result> SpendTokenAsync(
        ConfirmEmailRequest request,
        UserIdentifierType userId,
        CancellationToken cancellationToken)
    {
        var consumed = await tokenService
            .ValidateAndConsumeAsync(request.Email, request.Token, cancellationToken)
            .ConfigureAwait(false);
        if (consumed.IsSuccess && EqualityComparer<UserIdentifierType>.Default.Equals(consumed.Value, userId))
        {
            return Result.Success();
        }

        EmailConfirmationRejected(logger, "token rejected");
        return Result.Failure(EmailConfirmationErrors.InvalidToken(HandlerName));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Email address confirmed for user {UserId}")]
    private static partial void EmailConfirmed(ILogger logger, UserIdentifierType userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Email address confirmed for user {UserId} ({Proof})")]
    private static partial void EmailConfirmedWithProof(ILogger logger, UserIdentifierType userId, AccountProof proof);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {UserId} claimed by its email owner on confirmation; its password was replaced, its refresh sessions were revoked and any second factor was removed")]
    private static partial void AccountClaimed(ILogger logger, UserIdentifierType userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Email confirmation for account {UserId} needs a password proof; nothing was changed")]
    private static partial void PasswordProofRequired(ILogger logger, UserIdentifierType userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Email confirmation for account {UserId} cannot take a new password: its type does not implement IPasswordChangeableUser")]
    private static partial void PasswordNotChangeable(ILogger logger, UserIdentifierType userId);

    // No address and no account id, for the reason the password-reset rejection carries neither: the
    // confirmation endpoints answer identically whether or not the address exists.
    [LoggerMessage(Level = LogLevel.Information, Message = "Email confirmation request not actioned ({Reason})")]
    private static partial void EmailConfirmationRejected(ILogger logger, string reason);
}
