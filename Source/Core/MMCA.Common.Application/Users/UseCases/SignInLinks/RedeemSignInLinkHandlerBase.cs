using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.SignInLinks;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Users.UseCases.SignInLinks;

/// <summary>
/// The shared redeem-a-sign-in-link workflow (ADR-116): spend the single-use token, resolve the
/// account behind the address (creating it when an invitation allows), mark the address confirmed,
/// and open a session through <see cref="IAuthenticationService.SignInVerifiedEmailOwnerAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>The token is spent FIRST</b>, before the account is even looked up, matching
/// <c>ResetPasswordHandlerBase</c>. Looking the account up first would let a caller with no token learn
/// whether an address holds an account from how the request fails. Every rejection up to and including
/// the spend collapses to one <c>Authentication.InvalidSignInLink</c> error.
/// </para>
/// <para>
/// <b>Account creation is opt-in per app.</b> When the address has no account and the link was an
/// invitation carrying a <see cref="SignInLinkProfile"/>, the workflow calls
/// <see cref="ProvisionUser"/>; the default refuses, so an app that has not overridden it never
/// creates accounts through this path. A plain sign-in link never creates one.
/// </para>
/// <para>
/// <b>Redeeming confirms the address.</b> The link proves the caller reads the mailbox, which is the
/// proof email confirmation asks for, so an <see cref="IEmailConfirmableUser"/> that was unconfirmed is
/// confirmed in the same save.
/// </para>
/// <para>
/// <b>An unconfirmed account loses its password when a link confirms it.</b> The link proves the
/// mailbox, not the password that was set on the unconfirmed account, so when such an account holds
/// password material its refresh sessions are revoked first, then the account save also removes the
/// password (<see cref="IPasswordClearableUser.ClearPassword"/>); the owner sets a password through
/// forgot password.
/// An account type that holds password material but does not implement
/// <see cref="IPasswordClearableUser"/> is refused with the generic invalid-link answer and nothing
/// is saved. A confirmed account, and an account with no password, are unaffected.
/// </para>
/// </remarks>
/// <typeparam name="TUser">
/// The app's <c>User</c> aggregate; the workflow finds it by address through
/// <see cref="IEmailIdentifiedUser.Email"/> (<see cref="UserEmailLookup"/>).
/// </typeparam>
/// <typeparam name="TCommand">The app's redeem-sign-in-link command record.</typeparam>
/// <param name="unitOfWork">The unit of work the user aggregate is loaded and saved through.</param>
/// <param name="tokenService">Redeems the single-use sign-in token.</param>
/// <param name="authenticationService">Opens the session once the account is resolved.</param>
/// <param name="settings">The bound sign-in-link settings.</param>
/// <param name="logger">Logger for the sign-in-link audit lines.</param>
public abstract partial class RedeemSignInLinkHandlerBase<TUser, TCommand>(
    IUnitOfWork unitOfWork,
    ISignInLinkTokenService tokenService,
    IAuthenticationService authenticationService,
    IOptions<SignInLinkSettings> settings,
    ILogger logger) : ICommandHandler<TCommand, Result<AuthenticationResponse>>
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>, IEmailIdentifiedUser
    where TCommand : IRedeemSignInLinkCommand
{
    /// <summary>The unit of work (exposed for app-level extensions).</summary>
    protected IUnitOfWork UnitOfWork => unitOfWork;

    /// <summary>The bound sign-in-link settings.</summary>
    protected SignInLinkSettings Settings => settings.Value;

    /// <summary>
    /// The name reported as the <c>source</c> of any error this handler returns. Defaults to the
    /// runtime type name.
    /// </summary>
    protected virtual string HandlerName => GetType().Name;

    /// <inheritdoc />
    public async Task<Result<AuthenticationResponse>> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var request = command.Request;

        if (!Settings.Enabled)
        {
            return Rejected("sign-in links not enabled");
        }

        if (!Email.Create(request.Email).TryGetValue(out var email))
        {
            return Rejected("malformed address");
        }

        var consumed = await tokenService
            .ValidateAndConsumeAsync(email.Value, request.Token, cancellationToken)
            .ConfigureAwait(false);
        if (!consumed.TryGetValue(out var grant))
        {
            return Rejected("token rejected");
        }

        var resolved = await ResolveAccountAsync(email, grant, request, cancellationToken).ConfigureAwait(false);
        if (!resolved.TryGetValue(out var account))
        {
            return Result.Failure<AuthenticationResponse>(resolved.Errors);
        }

        var user = account.User;
        await OnEmailOwnershipProvedAsync(user, grant, account.ConfirmedByThisRedemption, cancellationToken)
            .ConfigureAwait(false);

        var session = await authenticationService
            .SignInVerifiedEmailOwnerAsync(user.Id, command.IpAddress, command.UserAgent, cancellationToken)
            .ConfigureAwait(false);

        if (session.IsSuccess)
        {
            SignedInByLink(logger, user.Id, grant.Purpose);
        }

        return session;
    }

    /// <summary>
    /// Creates the account for an invited address that has none yet. The default refuses, so an app
    /// creates accounts through sign-in links only by overriding this.
    /// </summary>
    /// <param name="email">The invited address.</param>
    /// <param name="profile">The name the invitation carried.</param>
    /// <param name="request">
    /// The redeem request. An override that records Terms of Service acceptance reads
    /// <see cref="RedeemSignInLinkRequest.AcceptedTerms"/> here, exactly as registration does.
    /// </param>
    /// <returns>
    /// The new, NOT yet persisted account (the workflow adds and saves it, with its address
    /// confirmed), or a failure that is returned to the caller as is.
    /// </returns>
    protected virtual Result<TUser> ProvisionUser(Email email, SignInLinkProfile profile, RedeemSignInLinkRequest request) =>
        Result.Failure<TUser>(SignInLinkErrors.InvalidLink(HandlerName));

    /// <summary>
    /// Post-commit side effect for an account <see cref="ProvisionUser"/> created (publish the
    /// app's registration event, say). Default: none.
    /// </summary>
    /// <param name="user">The saved account.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the side effect has run.</returns>
    protected virtual Task OnUserProvisionedAsync(TUser user, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>
    /// Runs after every successful redemption, for a new account and an existing one alike, once the
    /// address is confirmed and saved (link the address's pending records to the account, say).
    /// Default: none.
    /// </summary>
    /// <param name="user">The resolved account.</param>
    /// <param name="grant">What the redeemed link granted.</param>
    /// <param name="confirmedByThisRedemption">
    /// <see langword="true"/> when this redemption moved an <see cref="IEmailConfirmableUser"/> from
    /// unconfirmed to confirmed, so the aggregate's own <c>ConfirmEmail</c> transition already ran (and
    /// raised whatever it raises); <see langword="false"/> when the address was already confirmed, or
    /// the account type does not track confirmation. Lets an app announce the proof exactly once.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the side effect has run.</returns>
    protected virtual Task OnEmailOwnershipProvedAsync(
        TUser user,
        SignInLinkGrant grant,
        bool confirmedByThisRedemption,
        CancellationToken cancellationToken) =>
        Task.CompletedTask;

    private async Task<Result<ResolvedAccount>> ResolveAccountAsync(
        Email email,
        SignInLinkGrant grant,
        RedeemSignInLinkRequest request,
        CancellationToken cancellationToken)
    {
        var repository = unitOfWork.GetRepository<TUser, UserIdentifierType>();
        var untracked = await unitOfWork
            .GetReadRepository<TUser, UserIdentifierType>()
            .FindUntrackedByEmailAsync(email, cancellationToken)
            .ConfigureAwait(false);

        if (untracked is null)
        {
            return await ProvisionAccountAsync(email, grant, request, repository, cancellationToken).ConfigureAwait(false);
        }

        var user = await repository.GetByIdAsync(untracked.Id, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            SignInLinkRejected(logger, "account no longer resolvable");
            return Result.Failure<ResolvedAccount>(SignInLinkErrors.InvalidLink(HandlerName));
        }

        if (!IsUnconfirmed(user))
        {
            return Result.Success(new ResolvedAccount(user, ConfirmedByThisRedemption: false));
        }

        var confirmed = await ConfirmExistingAccountAsync(user, cancellationToken).ConfigureAwait(false);
        return confirmed.IsFailure
            ? Result.Failure<ResolvedAccount>(confirmed.Errors)
            : Result.Success(new ResolvedAccount(user, ConfirmedByThisRedemption: true));
    }

    /// <summary>
    /// Creates the account for an address with none, when the link was an invitation and the app's
    /// <see cref="ProvisionUser"/> allows it; refuses with the generic invalid-link answer otherwise.
    /// </summary>
    /// <param name="email">The invited address.</param>
    /// <param name="grant">What the redeemed link granted.</param>
    /// <param name="request">The redeem request.</param>
    /// <param name="repository">The tracked user repository the new account is added to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The saved account, the refusal, or the email conflict when a concurrent redemption or registration created the account first.</returns>
    private async Task<Result<ResolvedAccount>> ProvisionAccountAsync(
        Email email,
        SignInLinkGrant grant,
        RedeemSignInLinkRequest request,
        IRepository<TUser, UserIdentifierType> repository,
        CancellationToken cancellationToken)
    {
        if (grant.Profile is null)
        {
            SignInLinkRejected(logger, "no account for the address");
            return Result.Failure<ResolvedAccount>(SignInLinkErrors.InvalidLink(HandlerName));
        }

        var provisioned = ProvisionUser(email, grant.Profile, request);
        if (!provisioned.TryGetValue(out var created))
        {
            return Result.Failure<ResolvedAccount>(provisioned.Errors);
        }

        var wasUnconfirmed = IsUnconfirmed(created);
        var confirmed = ConfirmIfNeeded(created);
        if (confirmed.IsFailure)
        {
            return Result.Failure<ResolvedAccount>(confirmed.Errors);
        }

        await repository.AddAsync(created, cancellationToken).ConfigureAwait(false);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Do not catch general exception types: the persistence exception is not visible from this layer (see below)
        catch (Exception)
#pragma warning restore CA1031
        {
            // The lookup in ResolveAccountAsync is a check-then-act: two redemptions of one invitation
            // (a double tap, a retry), or an invitation racing a registration, both find no account and
            // the loser only fails here, on the unique email index. The same recovery as RegisterAsync:
            // re-check by address (CancellationToken.None, so a cancelled save can still be classified)
            // and RETURN the conflict. Never continue on this unit of work: the failed insert stays
            // tracked, and the session save that follows would re-issue it. Anything else rethrows.
            if (await AddressNowHasAccountAsync(email).ConfigureAwait(false))
            {
                SignInLinkRejected(logger, "account created concurrently");
                return Result.Failure<ResolvedAccount>(Error.Conflict(
                    AuthErrorCodes.EmailAlreadyExists,
                    "An account with this email already exists. Sign in instead.",
                    HandlerName));
            }

            throw;
        }

        await OnUserProvisionedAsync(created, cancellationToken).ConfigureAwait(false);

        AccountProvisioned(logger, created.Id);
        return Result.Success(new ResolvedAccount(created, wasUnconfirmed));
    }

    private async Task<bool> AddressNowHasAccountAsync(Email email) =>
        await unitOfWork
            .GetReadRepository<TUser, UserIdentifierType>()
            .FindUntrackedByEmailAsync(email, CancellationToken.None)
            .ConfigureAwait(false) is not null;

    /// <summary>
    /// Confirms an existing, unconfirmed account and saves it. When the account holds password
    /// material, its refresh sessions are revoked first (through
    /// <see cref="IAuthenticationService.RevokeAllSessionsAsync"/>, its own save), then the same account
    /// save removes the password and confirms the address. An account type that cannot remove its
    /// password is refused, and a failed revocation is returned, before the account is mutated.
    /// </summary>
    /// <param name="user">The tracked, unconfirmed account.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A success result, the invalid-link refusal, or the aggregate's failure.</returns>
    private async Task<Result> ConfirmExistingAccountAsync(TUser user, CancellationToken cancellationToken)
    {
        if (user is not IAuthUser authUser || !PasswordCredential.IsStored(authUser))
        {
            return await ConfirmAndSaveAsync(user, cancellationToken).ConfigureAwait(false);
        }

        // Decided before anything is mutated, so a refusal leaves the tracked account untouched.
        if (user is not IPasswordClearableUser clearable)
        {
            PasswordNotClearable(logger, user.Id);
            return Result.Failure(SignInLinkErrors.InvalidLink(HandlerName));
        }

        // Revoked before the account changes: a failure here leaves it unconfirmed with its
        // password, and a failure after it leaves it unconfirmed with no session to resume.
        var revoked = await authenticationService.RevokeAllSessionsAsync(user.Id, cancellationToken).ConfigureAwait(false);
        if (revoked.IsFailure)
        {
            return revoked;
        }

        var cleared = clearable.ClearPassword();
        if (cleared.IsFailure)
        {
            return cleared;
        }

        var saved = await ConfirmAndSaveAsync(user, cancellationToken).ConfigureAwait(false);
        if (saved.IsSuccess)
        {
            PasswordClearedOnConfirmation(logger, user.Id);
        }

        return saved;
    }

    /// <summary>Confirms the address on the tracked account and saves it.</summary>
    /// <param name="user">The tracked, unconfirmed account.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A success result, or the aggregate's failure (nothing saved).</returns>
    private async Task<Result> ConfirmAndSaveAsync(TUser user, CancellationToken cancellationToken)
    {
        var confirmed = ConfirmIfNeeded(user);
        if (confirmed.IsFailure)
        {
            return confirmed;
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    private static bool IsUnconfirmed(TUser user) => user is IEmailConfirmableUser { IsEmailConfirmed: false };

    private static Result ConfirmIfNeeded(TUser user) =>
        user is IEmailConfirmableUser { IsEmailConfirmed: false } confirmable
            ? confirmable.ConfirmEmail()
            : Result.Success();

    private Result<AuthenticationResponse> Rejected(string reason)
    {
        SignInLinkRejected(logger, reason);
        return Result.Failure<AuthenticationResponse>(SignInLinkErrors.InvalidLink(HandlerName));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "User {UserId} signed in with a sign-in link ({Purpose})")]
    private static partial void SignedInByLink(ILogger logger, UserIdentifierType userId, SignInLinkPurpose purpose);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {UserId} created from an invitation link")]
    private static partial void AccountProvisioned(ILogger logger, UserIdentifierType userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Account {UserId} confirmed by a sign-in link; its password was removed and its refresh sessions were revoked")]
    private static partial void PasswordClearedOnConfirmation(ILogger logger, UserIdentifierType userId);

    // Logged only after the token was spent, so the account id reveals nothing the caller did not prove.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in link redemption refused for unconfirmed account {UserId}: it holds a password and its type does not implement IPasswordClearableUser")]
    private static partial void PasswordNotClearable(ILogger logger, UserIdentifierType userId);

    // No address and no account id: the endpoint answers identically whether or not the address exists.
    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in link redemption not actioned ({Reason})")]
    private static partial void SignInLinkRejected(ILogger logger, string reason);

    /// <summary>The account a redemption resolved, and whether this redemption confirmed its address.</summary>
    /// <param name="User">The tracked (or just saved) account.</param>
    /// <param name="ConfirmedByThisRedemption">Whether the aggregate's confirm transition ran in this redemption.</param>
    private readonly record struct ResolvedAccount(TUser User, bool ConfirmedByThisRedemption);
}
