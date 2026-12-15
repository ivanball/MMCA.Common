using System.Diagnostics.CodeAnalysis;
using MMCA.Common.Application.Extensions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Services.Resilience;
using MMCA.Common.Application.Users;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Auth;

/// <content>
/// Password sign-in: the <see cref="LoginAsync"/> workflow and the credential, failure-logging and
/// rehash helpers it uses.
/// </content>
public abstract partial class AuthenticationServiceBase<TUser>
{
    /// <inheritdoc />
    /// <remarks>
    /// Every call is counted once on the <c>MMCA.Common.Auth</c> meter (<c>mmca.auth.signin</c>, tagged
    /// by <c>outcome</c>: <c>success</c>, <c>invalid_credentials</c>, <c>locked_out</c>,
    /// <c>second_factor_required</c>, <c>second_factor_failed</c>, <c>email_not_confirmed</c> or
    /// <c>rejected</c>), and every outcome but <c>success</c> writes one Warning through
    /// <see cref="AuthenticationValidators.Logger"/> carrying the outcome and a truncated hash of the normalized address, never
    /// the address. A request that fails validation counts as <c>invalid_credentials</c>.
    /// </remarks>
    public async Task<Result<AuthenticationResponse>> LoginAsync(
        LoginRequest request,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        var validationResult = await validators.Login.ValidateAsync(request, cancellationToken).ConfigureAwait(false);
        if (!validationResult.IsValid)
        {
            return SignInFailed(
                AuthSignInMetrics.InvalidCredentials,
                request.Email,
                Result.Failure<AuthenticationResponse>(validationResult.ToErrors(nameof(LoginAsync))));
        }

        // ADR-029 / BR-212: exponential-backoff lockout.
        var lockoutResult = await loginProtection.CheckLockoutAsync(request.Email, ipAddress, cancellationToken).ConfigureAwait(false);
        if (lockoutResult.IsFailure)
        {
            return SignInFailed(
                AuthSignInMetrics.LockedOut,
                request.Email,
                Result.Failure<AuthenticationResponse>(lockoutResult.Errors));
        }

        // Normalize to the Email value object so the EF predicate compares same-typed converted
        // values (an invalid email yields a null VO that simply matches no user → invalid creds).
        var loginEmail = Email.Create(request.Email).Value;

        // Step 1: Untracked fetch — validate credentials without change-tracker overhead.
        // Soft-deleted accounts are excluded by EF query filters, returning the generic 401.
        var untracked = await unitOfWork
            .GetReadRepository<TUser, UserIdentifierType>()
            .FindUntrackedByEmailAsync(loginEmail, cancellationToken)
            .ConfigureAwait(false);

        // SECURITY: an account with no stored credential material (the shape an external-OAuth
        // account carries, ADR-036) can never be reached by password login, and neither can a machine
        // client's service account (ADR-140), whatever it stores. Both are answered exactly like an
        // unknown address, cost included, so none of the three can be told apart.
        if (!CanSignInWithPassword(untracked))
        {
            BurnPasswordVerificationCost(request.Password);
            await loginProtection.IncrementFailedAttemptsAsync(request.Email, ipAddress, cancellationToken).ConfigureAwait(false);
            return SignInFailed(
                AuthSignInMetrics.InvalidCredentials,
                request.Email,
                Result.Failure<AuthenticationResponse>(
                    Error.Unauthorized("Auth.InvalidCredentials", "Invalid email or password.", nameof(LoginAsync))));
        }

        if (!passwordHasher.VerifyPassword(request.Password, untracked.PasswordHash, untracked.PasswordSalt))
        {
            await loginProtection.IncrementFailedAttemptsAsync(request.Email, ipAddress, cancellationToken).ConfigureAwait(false);
            return SignInFailed(
                AuthSignInMetrics.InvalidCredentials,
                request.Email,
                Result.Failure<AuthenticationResponse>(
                    Error.Unauthorized("Auth.InvalidCredentials", "Invalid email or password.", nameof(LoginAsync))));
        }

        // App gate (e.g. deactivated-account rejection) runs AFTER the password check on purpose:
        // reaching it proves the caller owns the account, so the gate's distinct status message is
        // told to the owner rather than to anyone sweeping addresses. Running it first would make
        // account state readable with no credential at all, and would skip the failed-attempt counter.
        var candidateResult = await ValidateLoginCandidateAsync(untracked, cancellationToken).ConfigureAwait(false);
        if (candidateResult.IsFailure)
        {
            return SignInFailed(
                AuthSignInMetrics.Rejected,
                request.Email,
                Result.Failure<AuthenticationResponse>(candidateResult.Errors));
        }

        // Both gates below run AFTER the password check, for the same reason the app gate does: they
        // return distinct, actionable errors ("confirm your address", "send a code"), and reaching
        // them proves the caller owns the account, so neither is readable by anyone sweeping
        // addresses.
        var confirmationResult = CheckEmailConfirmed(untracked);
        if (confirmationResult.IsFailure)
        {
            return SignInFailed(
                AuthSignInMetrics.EmailNotConfirmed,
                request.Email,
                Result.Failure<AuthenticationResponse>(confirmationResult.Errors));
        }

        var secondFactor = await ChallengeSecondFactorCountingFailuresAsync(untracked.Id, request, ipAddress, cancellationToken)
            .ConfigureAwait(false);
        if (secondFactor.IsFailure)
        {
            return SignInFailed(
                AuthSignInMetrics.ForSecondFactorFailure(secondFactor.Errors),
                request.Email,
                Result.Failure<AuthenticationResponse>(secondFactor.Errors));
        }

        // Step 2: Tracked re-fetch. Refresh tokens live in their own session rows, so this fetch is
        // purely about the instance the app's CreateAccessToken hook mints from (apps reach linked
        // aggregates and navigations through it), and the second lookup is what turns a race that
        // deleted the account between the two steps into a clean 404.
        var user = await Repository.GetByIdAsync(untracked.Id, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            // The account vanished between the two reads: counted as invalid_credentials like an
            // unknown address, and answered NotFound.
            return SignInFailed(
                AuthSignInMetrics.InvalidCredentials,
                request.Email,
                Result.Failure<AuthenticationResponse>(
                    Error.NotFound.WithSource(nameof(LoginAsync)).WithTarget(typeof(TUser).Name)));
        }

        // Reset failed attempts and lockout on successful login.
        await loginProtection.ResetFailedAttemptsAsync(request.Email, ipAddress, cancellationToken).ConfigureAwait(false);

        Result<AuthenticationResponse> issued;
        _multiFactorMethod = MultiFactorMethodFor(secondFactor.Value);
        try
        {
            // The challenge above already ran for this request, so the issuance does not repeat it.
            issued = await IssueTokensCoreAsync(user, ipAddress, userAgent, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _multiFactorMethod = null;
        }

        if (issued.IsFailure)
        {
            return SignInFailed(AuthSignInMetrics.Rejected, request.Email, issued);
        }

        AuthSignInMetrics.Record(AuthSignInMetrics.Success);

        await RehashPasswordIfNeededAsync(issued, user, request.Password).ConfigureAwait(false);

        return issued;
    }

    /// <summary>
    /// Whether the account carries stored password material at all. An external-OAuth account
    /// carries none (ADR-036), and password login is not a path such an account has.
    /// </summary>
    private static bool HasStoredCredential(TUser user) => PasswordCredential.IsStored(user);

    /// <summary>
    /// Whether password login is a path this candidate has at all: an account that exists, is not a
    /// machine client's service account (ADR-140), and carries stored password material.
    /// </summary>
    private static bool CanSignInWithPassword([NotNullWhen(true)] TUser? user) =>
        user is not null && !user.IsServiceAccount && HasStoredCredential(user);

    /// <summary>
    /// Runs one throwaway key derivation so a login branch that never reaches the real verification
    /// still pays its cost. Without it the 401 for an address with no usable credential comes back
    /// in a fraction of the time a real check takes, which is a membership oracle.
    /// </summary>
    /// <remarks>
    /// The derivation is the hasher's own <see cref="IPasswordHasher.BurnVerificationCost"/>, which
    /// costs what verifying a record at the hasher's CURRENT parameters costs, so an unknown address
    /// costs the same as every new, changed, reset or rehashed account. A record still on an older work
    /// factor takes longer until its first sign-in re-derives it. A verification against fixed decoy material would
    /// not do: a hasher that rejects material of the wrong size before deriving anything (the shipped
    /// one does) answers it instantly once the decoy's sizes stop matching its own, which silently
    /// reopens the timing gap.
    /// </remarks>
    private void BurnPasswordVerificationCost(string password)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            return;
        }

        passwordHasher.BurnVerificationCost(password);
    }

    /// <summary>
    /// Records a failed sign-in outcome on the <c>MMCA.Common.Auth</c> meter and writes its one Warning
    /// line (outcome plus a truncated hash of the normalized address), then hands the failure back.
    /// </summary>
    /// <param name="outcome">The outcome tag value.</param>
    /// <param name="email">The address from the request, hashed before it is logged.</param>
    /// <param name="failure">The failure to return.</param>
    /// <returns><paramref name="failure"/>, unchanged.</returns>
    private Result<AuthenticationResponse> SignInFailed(
        string outcome,
        string? email,
        Result<AuthenticationResponse> failure)
    {
        AuthSignInMetrics.Record(outcome);
        AuthenticationServiceLog.SignInFailed(validators.Logger, outcome, AuthenticationServiceLog.EmailLogHash(email));
        return failure;
    }

    /// <summary>
    /// Upgrades the stored hash to the hasher's current format and work factor after a successful
    /// sign-in, while the verified plaintext is still in hand. Runs only when the app's <c>User</c>
    /// opts in through <see cref="IPasswordRehashableUser"/> and the hasher reports
    /// <see cref="IPasswordHasher.NeedsRehash"/>.
    /// </summary>
    /// <remarks>
    /// It runs AFTER the tokens are issued and saves on its own through the unit of work, so the
    /// session save never carries the user row and a failure here (a refused invariant, a
    /// concurrency conflict, a dropped connection) cannot fail a sign-in that has already succeeded:
    /// a refused invariant is logged as <c>PasswordRehashRejected</c> and returns, any other failure is
    /// logged and counted through <see cref="BestEffort"/>, and the record is simply upgraded on
    /// a later sign-in. <see cref="CancellationToken.None"/> is deliberate: the sign-in is complete,
    /// and an abandoned request must not turn into a cancellation surfacing from it.
    /// </remarks>
    /// <param name="issued">The token issuance result; nothing is rehashed unless it succeeded.</param>
    /// <param name="user">The tracked user that has just signed in.</param>
    /// <param name="password">The verified plaintext password.</param>
    private Task RehashPasswordIfNeededAsync(Result<AuthenticationResponse> issued, TUser user, string password)
    {
        if (issued.IsFailure || user is not IPasswordRehashableUser rehashable)
        {
            return Task.CompletedTask;
        }

        return BestEffort.ExecuteAsync(
            PasswordRehashOperation,
            validators.Logger,
            async ct =>
            {
                if (!passwordHasher.NeedsRehash(rehashable.PasswordHash))
                {
                    return;
                }

                var (hash, salt) = passwordHasher.HashPassword(password);
                var applied = rehashable.RehashPassword(hash, salt);
                if (applied.IsFailure)
                {
                    AuthenticationServiceLog.PasswordRehashRejected(
                        validators.Logger,
                        user.Id,
                        string.Join(", ", applied.Errors.Select(e => e.Code)));
                    return;
                }

                await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
            },
            CancellationToken.None);
    }
}
