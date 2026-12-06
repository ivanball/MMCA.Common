using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.EmailConfirmation;
using MMCA.Common.Application.Auth.Legal;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Extensions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Resilience;
using MMCA.Common.Application.Users;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.Globalization;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Auth;

/// <summary>
/// The shared authentication workflow (login, registration, token refresh, revocation, the device and
/// sign-in lists, and sign-in by a redeemed link or a verified passkey). The workflow (validate-first, ADR-029 lockout/rate-limit checks, the untracked-then-tracked dual-fetch,
/// and the hand-off of every session decision to <see cref="IAuthSessionIssuer"/>) lives once here;
/// everything genuinely app-specific stays in the sealed subclass via hooks:
/// <list type="bullet">
///   <item><see cref="EmailExistsAsync"/>: the app decides whether a soft-deleted account still holds
///     its address. The sign-in lookup itself is the framework's (<see cref="UserEmailLookup"/>, over
///     the app's <see cref="IEmailIdentifiedUser.Email"/>).</item>
///   <item><see cref="CreateUser"/> — the app's factory, default role and profile fields.</item>
///   <item><see cref="CreateAccessToken"/> — the app's claim set (e.g. <c>speaker_id</c> vs
///     <c>customer_id</c>) and display-name choice.</item>
///   <item><see cref="ValidateLoginCandidateAsync"/> / <see cref="ValidateRefreshCandidateAsync"/> — extra
///     gates such as a deactivated-account check.</item>
///   <item><see cref="OnUserRegisteredAsync"/> — the post-commit side-effect (publish an integration
///     event, or re-fetch to pick up a linked aggregate id written by a domain-event handler) returning
///     the instance to mint the first token from.</item>
/// </list>
/// <c>ExternalLoginAsync</c> stays app-level and is abstract here, since OAuth account linking is
/// coupled to the app's <c>User</c> factory surface: an app with no external sign-in implements it as
/// an explicit refusal, and a signature change is a compile error in every app, never a silent bypass.
/// <para>
/// <b>This class decides who is signed in; <see cref="IAuthSessionIssuer"/> decides what they are
/// handed.</b> Once a caller is proved, the multi-device refresh sessions (hashed at rest), BR-205
/// rotation with BR-206 reuse detection, the per-user session cap and the <c>sid</c>, <c>mfa</c> and
/// <c>auth_time</c> claims stamped on the minted access token are the issuer's job, so this workflow never touches a session row.
/// </para>
/// </summary>
/// <typeparam name="TUser">
/// The app's <c>User</c> aggregate; sign-in finds it by address through
/// <see cref="IEmailIdentifiedUser.Email"/> (<see cref="UserEmailLookup"/>).
/// </typeparam>
/// <param name="unitOfWork">The unit of work the user aggregate is loaded and saved through.</param>
/// <param name="passwordHasher">Verifies and derives credential material.</param>
/// <param name="loginProtection">The ADR-029 lockout and registration rate limiter.</param>
/// <param name="validators">The request validators for login, registration and refresh.</param>
/// <param name="sessionIssuer">Issues, rotates and revokes the access/refresh pair behind each device.</param>
/// <param name="twoFactor">
/// Optional second-factor challenge. Optional and defaulted so every existing subclass keeps
/// compiling untouched (the <c>ChangePasswordHandlerBase</c> precedent). While it is null the
/// challenge comes from <see cref="AuthenticationValidators.TwoFactor"/>, which the container fills
/// once the host calls <c>AddTwoFactorAuthentication</c>; with neither, the sign-in flow has no
/// second-factor step at all. An explicit argument wins over the validators' one.
/// </param>
/// <param name="emailConfirmationSettings">
/// Optional email-confirmation options. Supplied only by an app that has adopted confirmation, and
/// even then the sign-in gate stays off until <c>RequireConfirmedEmail</c> is set AND the app's
/// <c>User</c> implements <see cref="IEmailConfirmableUser"/>.
/// </param>
public abstract class AuthenticationServiceBase<TUser>(
    IUnitOfWork unitOfWork,
    IPasswordHasher passwordHasher,
    ILoginProtectionService loginProtection,
    AuthenticationValidators validators,
    IAuthSessionIssuer sessionIssuer,
    ITwoFactorAuthenticator? twoFactor = null,
    IOptions<EmailConfirmationSettings>? emailConfirmationSettings = null) : IAuthenticationService
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>, IAuthUser, IEmailIdentifiedUser
{
    /// <summary>The best-effort operation name (and metric tag) for the sign-in rehash.</summary>
    private const string PasswordRehashOperation = "password-rehash";

    /// <summary>
    /// The second-factor method that satisfied THIS request's challenge, or null. Armed by
    /// <see cref="LoginAsync"/> before the token is minted and carried over by
    /// <see cref="RefreshTokenAsync"/> from the presented token, so a rotation does not silently drop
    /// a step-up the user already performed.
    /// </summary>
    /// <remarks>
    /// A plain field for the same reason the issuer's session arming is one: this service is scoped,
    /// resolved per request, and one request issues one token pair.
    /// </remarks>
    private string? _multiFactorMethod;

    /// <summary>
    /// The sign-in instant (<c>auth_time</c>) the presented token carried, armed by
    /// <see cref="RefreshTokenAsync"/> so the rotated token keeps it UNCHANGED, or null. A sign-in
    /// leaves it null: the issuer stamps the instant of the session it opens. A plain field for the reason
    /// <see cref="_multiFactorMethod"/> is one.
    /// </summary>
    private DateTimeOffset? _authenticatedAt;

    /// <summary>The unit of work (exposed for app-level workflows such as external login).</summary>
    protected IUnitOfWork UnitOfWork => unitOfWork;

    /// <summary>
    /// The token service (exposed for app-level workflows such as external login).
    /// <para>
    /// Minting through this property rather than through an injected <see cref="ITokenService"/> is
    /// what puts the <c>sid</c>, <c>mfa</c> and <c>auth_time</c> claims on the token: while the
    /// workflow is issuing or rotating a session, this instance (the
    /// <see cref="IAuthSessionIssuer.TokenService"/>) stamps them onto every access token it mints. A
    /// subclass that mints from its own <see cref="ITokenService"/> reference still produces a valid
    /// token, just one with no <c>sid</c>, <c>mfa</c> or <c>auth_time</c> (so passkey registration
    /// and two-factor enrollment refuse it).
    /// </para>
    /// </summary>
    protected ITokenService TokenService => sessionIssuer.TokenService;

    /// <summary>The user repository resolved from the unit of work.</summary>
    protected IRepository<TUser, UserIdentifierType> Repository =>
        unitOfWork.GetRepository<TUser, UserIdentifierType>();

    /// <summary>
    /// The Terms of Service version the host currently requires, or <see langword="null"/> when terms
    /// acceptance is not configured. Read from <see cref="AuthenticationValidators.CurrentTermsVersion"/>
    /// (the registration parameter object), so adopting the feature adds no constructor dependency
    /// here or in the app's subclass: the host calls <c>AddLegalAcceptance(configuration)</c> and sets
    /// <c>Legal:CurrentTermsVersion</c>.
    /// <para>
    /// When it is non-null, <see cref="RegisterAsync"/> has already refused any request whose
    /// <see cref="RegisterRequest.AcceptedTerms"/> is false by the time <see cref="CreateUser"/> runs,
    /// so a <see cref="CreateUser"/> override stamps this version on the new user (for example
    /// <c>user.AcceptTerms(CurrentTermsVersion, now)</c> on an <see cref="ILegalAcceptingUser"/>).
    /// An external-login path that creates users outside <see cref="RegisterAsync"/> leaves them
    /// unstamped, and the UI's acceptance gate asks them on first sign-in.
    /// </para>
    /// </summary>
    protected string? CurrentTermsVersion => validators.CurrentTermsVersion;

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
        var lockoutResult = await loginProtection.CheckLockoutAsync(request.Email, cancellationToken).ConfigureAwait(false);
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
            await loginProtection.IncrementFailedAttemptsAsync(request.Email, cancellationToken).ConfigureAwait(false);
            return SignInFailed(
                AuthSignInMetrics.InvalidCredentials,
                request.Email,
                Result.Failure<AuthenticationResponse>(
                    Error.Unauthorized("Auth.InvalidCredentials", "Invalid email or password.", nameof(LoginAsync))));
        }

        if (!passwordHasher.VerifyPassword(request.Password, untracked.PasswordHash, untracked.PasswordSalt))
        {
            await loginProtection.IncrementFailedAttemptsAsync(request.Email, cancellationToken).ConfigureAwait(false);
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

        var secondFactor = await ChallengeSecondFactorCountingFailuresAsync(untracked.Id, request, cancellationToken)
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
        await loginProtection.ResetFailedAttemptsAsync(request.Email, cancellationToken).ConfigureAwait(false);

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

    /// <inheritdoc />
    public async Task<Result<AuthenticationResponse>> RegisterAsync(
        RegisterRequest request,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        var validationResult = await validators.Register.ValidateAsync(request, cancellationToken).ConfigureAwait(false);
        if (!validationResult.IsValid)
        {
            return Result.Failure<AuthenticationResponse>(validationResult.ToErrors(nameof(RegisterAsync)));
        }

        // Terms of Service: only when the host configured a current version. The client sends a
        // plain flag (the anonymous register page cannot read the version); CreateUser stamps the
        // configured version through CurrentTermsVersion.
        if (CurrentTermsVersion is not null && !request.AcceptedTerms)
        {
            return Result.Failure<AuthenticationResponse>(LegalAcceptanceErrors.TermsNotAccepted(nameof(RegisterAsync)));
        }

        // ADR-029 / BR-213: IP-based registration rate limiting.
        var rateLimitResult = await loginProtection.CheckRegistrationRateLimitAsync(ipAddress, cancellationToken).ConfigureAwait(false);
        if (rateLimitResult.IsFailure)
        {
            return Result.Failure<AuthenticationResponse>(rateLimitResult.Errors);
        }

        var registerEmail = Email.Create(request.Email).Value;
        var emailExists = await EmailExistsAsync(registerEmail, cancellationToken).ConfigureAwait(false);
        if (emailExists)
        {
            return EmailAlreadyExistsFailure();
        }

        var (hash, salt) = passwordHasher.HashPassword(request.Password);
        var userResult = CreateUser(request, hash, salt);
        if (!userResult.TryGetValue(out var user))
        {
            return Result.Failure<AuthenticationResponse>(userResult.Errors);
        }

        var cultureResult = SeedRegistrationCulture(user);
        if (cultureResult.IsFailure)
        {
            return Result.Failure<AuthenticationResponse>(cultureResult.Errors);
        }

        await Repository.AddAsync(user, cancellationToken).ConfigureAwait(false);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Do not catch general exception types: the persistence exception is not visible from this layer (see below)
        catch (Exception)
#pragma warning restore CA1031
        {
            // The email lookup above is a check-then-act: two concurrent registrations for the same
            // address both pass it, and the loser only fails here, on the insert. Every consumer
            // puts a unique index on Email (filtered on IsDeleted, so only live accounts collide), so this
            // save is where the race actually surfaces, and without this catch it surfaces as a
            // generic 500 instead of the 409 a serialized pair of requests would have produced.
            //
            // The catch is deliberately broad: Application has no EF Core dependency (by layer
            // rule), so DbUpdateException is not a type this file can name. The re-check is what
            // narrows it. If the address exists now, the concurrent registration is the cause and
            // the caller gets the same conflict the serial path returns; anything else rethrows
            // untouched, so a genuine persistence fault still reaches the exception middleware.
            //
            // CancellationToken.None: the re-check has to run even when the caller's token is what
            // aborted the save, otherwise a cancelled save could never be classified.
            if (await EmailExistsAsync(registerEmail, CancellationToken.None).ConfigureAwait(false))
            {
                return EmailAlreadyExistsFailure();
            }

            throw;
        }

        // Post-commit hook: publish the app's registration side-effect (integration event) and/or
        // re-fetch so the first token can carry an id written post-commit by a domain-event handler.
        var tokenUser = await OnUserRegisteredAsync(user, cancellationToken).ConfigureAwait(false);

        // BR-213: count this registration against the caller's IP.
        await loginProtection.IncrementRegistrationCountAsync(ipAddress, cancellationToken).ConfigureAwait(false);

        // Registration opens no session exactly when sign-in would refuse the new account: the same
        // virtual gate decides both, so a subclass override of it moves them together. The account
        // exists and the result is a success; the app sends the confirmation mail as it already does.
        if (CheckEmailConfirmed(tokenUser).IsFailure)
        {
            return Result.Success(RegistrationOutcome.ConfirmationPending);
        }

        // The session is opened AFTER the user save because it carries the user id, which a
        // store-generated key only has once the insert has run.
        return await IssueTokensCoreAsync(tokenUser, ipAddress, userAgent, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Result<AuthenticationResponse>> RefreshTokenAsync(
        RefreshTokenRequest request,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        var validationResult = await validators.Refresh.ValidateAsync(request, cancellationToken).ConfigureAwait(false);
        if (!validationResult.IsValid)
        {
            return Result.Failure<AuthenticationResponse>(validationResult.ToErrors(nameof(RefreshTokenAsync)));
        }

        // Extract claims from the expired JWT — signature validation still applies,
        // only the lifetime check is skipped.
        var principal = TokenService.GetPrincipalFromExpiredToken(request.AccessToken);
        if (principal is null)
        {
            return Result.Failure<AuthenticationResponse>(
                Error.Unauthorized("Auth.InvalidToken", "Invalid access token.", nameof(RefreshTokenAsync)));
        }

        // The identifier rides the standard `sub` claim; ClaimsPrincipalExtensions also accepts the
        // NameIdentifier form the bearer handler maps it to, and parses through IParsable so the
        // solution-wide identifier alias can change shape without editing this.
        var userId = principal.GetUserId();
        if (userId is null)
        {
            return Result.Failure<AuthenticationResponse>(
                Error.Unauthorized("Auth.InvalidToken", "Invalid access token claims.", nameof(RefreshTokenAsync)));
        }

        var user = await Repository.GetByIdAsync(userId.Value, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure<AuthenticationResponse>(CreateRefreshUserMissingError());
        }

        // App gate (e.g. deactivated-account rejection).
        var candidateResult = await ValidateRefreshCandidateAsync(user, cancellationToken).ConfigureAwait(false);
        if (candidateResult.IsFailure)
        {
            return Result.Failure<AuthenticationResponse>(candidateResult.Errors);
        }

        // The step-up the user already performed is carried across the rotation. The claim is read off
        // the presented access token, whose SIGNATURE was validated above (only its lifetime was
        // skipped), so this is the framework's own assertion coming back rather than caller input.
        // Dropping it instead would quietly demote a signed-in session every fifteen minutes and make
        // every role that requires a second factor unreachable without a fresh sign-in.
        _multiFactorMethod = principal.FindMultiFactorMethod();

        // The sign-in instant rides the rotation the same way, and unchanged: a refresh is not a sign-in,
        // so a stolen refresh token cannot make its session look recently signed in (ADR-139). A token
        // with no auth_time (minted before the claim shipped) rotates into one with none.
        _authenticatedAt = principal.FindAuthTime();
        try
        {
            // The issuer resolves the presented token (reuse detection included) and mints the
            // successor's access token through the hook, so the new `sid` follows the rotation.
            return await sessionIssuer.RotateAsync(
                user.Id,
                request.RefreshToken,
                sessionId => CreateAccessTokenForSession(user, sessionId),
                ipAddress,
                userAgent,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _multiFactorMethod = null;
            _authenticatedAt = null;
        }
    }

    /// <inheritdoc />
    public async Task<Result> RevokeTokenAsync(
        UserIdentifierType userId,
        string? refreshToken = null,
        CancellationToken cancellationToken = default)
    {
        var user = await Repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure(Error.NotFound.WithSource(nameof(RevokeTokenAsync)).WithTarget(typeof(TUser).Name));
        }

        await sessionIssuer.SignOutAsync(userId, refreshToken, cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> RevokeAllSessionsAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        var user = await Repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure(Error.NotFound.WithSource(nameof(RevokeAllSessionsAsync)).WithTarget(typeof(TUser).Name));
        }

        await sessionIssuer.SignOutEverywhereAsync(userId, cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }

    /// <inheritdoc />
    /// <remarks>No user lookup is involved, so a list is one query (see <see cref="IAuthSessionIssuer.ListActiveAsync"/>).</remarks>
    public async Task<Result<IReadOnlyList<RefreshSessionSummaryResponse>>> GetSessionsAsync(
        UserIdentifierType userId,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default)
    {
        var summaries = await sessionIssuer.ListActiveAsync(userId, currentSessionId, cancellationToken).ConfigureAwait(false);

        return Result.Success(summaries);
    }

    /// <inheritdoc />
    /// <remarks>No user lookup is involved, so a history is one query (see <see cref="IAuthSessionIssuer.ListSignInsAsync"/>).</remarks>
    public async Task<Result<IReadOnlyList<SignInSummaryResponse>>> GetSignInsAsync(
        UserIdentifierType userId,
        Guid? currentSessionId = null,
        CancellationToken cancellationToken = default)
    {
        var signIns = await sessionIssuer.ListSignInsAsync(userId, currentSessionId, cancellationToken).ConfigureAwait(false);

        return Result.Success(signIns);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Ownership is checked by the issuer's store query, so another account's session id and an id
    /// that never existed produce the same <c>NotFound</c> (see
    /// <see cref="IAuthSessionIssuer.RevokeSessionAsync"/>).
    /// </remarks>
    public Task<Result> RevokeSessionByIdAsync(
        UserIdentifierType userId,
        Guid sessionId,
        CancellationToken cancellationToken = default) =>
        sessionIssuer.RevokeSessionAsync(userId, sessionId, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Abstract: the app implements it (OAuth linking is coupled to its <c>User</c> factory), or refuses
    /// it explicitly when it offers no external sign-in.
    /// </remarks>
    public abstract Task<Result<AuthenticationResponse>> ExternalLoginAsync(
        string loginProvider,
        string providerKey,
        string email,
        string firstName,
        string lastName,
        bool emailVerified,
        CancellationToken cancellationToken = default);

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Runs the gates a password sign-in runs once the credential is proved, in the same order: the
    /// app gate (<see cref="ValidateLoginCandidateAsync"/>, a deactivated account say), then the
    /// second factor. The email-confirmation gate is skipped on purpose: redeeming the link IS the
    /// proof that gate asks for.
    /// </para>
    /// <para>
    /// <b>An account with a second factor is refused, never signed in.</b> The link proves only that
    /// the caller reads the mailbox, so honoring it would let mailbox access alone bypass the factor
    /// the owner enrolled. The challenge runs with no code, which an enrolled account always fails.
    /// </para>
    /// </remarks>
    public async Task<Result<AuthenticationResponse>> SignInVerifiedEmailOwnerAsync(
        UserIdentifierType userId,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        // A service account (ADR-140) has no mailbox to prove; it reads exactly like an unknown account.
        var user = await Repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null || user.IsServiceAccount)
        {
            return Result.Failure<AuthenticationResponse>(
                SignInLinks.SignInLinkErrors.InvalidLink(nameof(SignInVerifiedEmailOwnerAsync)));
        }

        var candidateResult = await ValidateLoginCandidateAsync(user, cancellationToken).ConfigureAwait(false);
        if (candidateResult.IsFailure)
        {
            return Result.Failure<AuthenticationResponse>(candidateResult.Errors);
        }

        var secondFactor = await ChallengeSecondFactorAsync(userId, code: null, cancellationToken).ConfigureAwait(false);
        if (secondFactor.IsFailure || secondFactor.Value != TwoFactorOutcome.NotEnrolled)
        {
            return Result.Failure<AuthenticationResponse>(
                SignInLinks.SignInLinkErrors.SecondFactorRequired(nameof(SignInVerifiedEmailOwnerAsync)));
        }

        return await IssueTokensCoreAsync(user, ipAddress, userAgent, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Runs the app gate a password sign-in runs once the credential is proved
    /// (<see cref="ValidateLoginCandidateAsync"/>), then mints through the same private issuance a
    /// password sign-in uses (<c>IssueTokensCoreAsync</c>, the core of <see cref="IssueTokensAsync"/>),
    /// so the session, the cap and the <c>sid</c> claim are exactly a password sign-in's.
    /// </para>
    /// <para>
    /// <b>No second-factor challenge.</b> A passkey is possession of the authenticator plus its own
    /// user verification, so it satisfies the second factor itself: the token carries
    /// <c>mfa=passkey</c>, and <see cref="RefreshTokenAsync"/> carries it across rotations like
    /// <c>otp</c>. The email-confirmation gate is skipped as well: a passkey can only have been
    /// registered by a signed-in account that already passed it.
    /// </para>
    /// </remarks>
    public async Task<Result<AuthenticationResponse>> SignInWithPasskeyAsync(
        UserIdentifierType userId,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        // A service account (ADR-140) never signs in with a passkey; it reads like a vanished account.
        var user = await Repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null || user.IsServiceAccount)
        {
            return Result.Failure<AuthenticationResponse>(
                Passkeys.PasskeyErrors.AssertionFailed(nameof(SignInWithPasskeyAsync)));
        }

        var candidateResult = await ValidateLoginCandidateAsync(user, cancellationToken).ConfigureAwait(false);
        if (candidateResult.IsFailure)
        {
            return Result.Failure<AuthenticationResponse>(candidateResult.Errors);
        }

        _multiFactorMethod = AuthClaimTypes.MultiFactorMethodPasskey;
        try
        {
            return await IssueTokensCoreAsync(user, ipAddress, userAgent, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _multiFactorMethod = null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// A stored password hash counts, and so does whatever <see cref="HasExternalLoginAsync"/> reports
    /// (no external login unless the app overrides it). A vanished account answers
    /// <see langword="false"/>.
    /// </remarks>
    public async Task<bool> HasSignInMethodBesidesPasskeysAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        var user = await Repository.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return false;
        }

        return user.PasswordHash is { Length: > 0 }
            || await HasExternalLoginAsync(user, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the account has an external (OAuth/OIDC) login it can sign in with. Asked only by
    /// <see cref="HasSignInMethodBesidesPasskeysAsync"/>, before an account's last passkey is deleted.
    /// The default answers <see langword="false"/>; an app whose <c>ExternalLoginAsync</c> links
    /// accounts overrides it (for example <c>user.LoginProvider is not null</c>).
    /// </summary>
    /// <param name="user">The account.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when the account has an external login.</returns>
    protected virtual Task<bool> HasExternalLoginAsync(TUser user, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    /// <summary>
    /// Opens a refresh session for the user, persists it, and returns the token-pair response. Shared
    /// by the login/registration flows and reusable by app-level flows (e.g. external login). The
    /// user's other sessions are untouched, except for the oldest one when the per-user cap is full.
    /// <para>
    /// <b>Never for a service account.</b> A machine client's service account (ADR-140,
    /// <see cref="IAuthUser.IsServiceAccount"/>) obtains tokens only through the client credentials
    /// grant, which opens no session. Every interactive sign-in mints through the private issuance core
    /// this method ends in: app-level flows (external login) through this method, the framework's own
    /// sign-ins (password, registration, sign-in link, passkey) directly. The service-account refusal
    /// lives in that core, so it is the backstop behind the earlier, path-specific ones on every path.
    /// </para>
    /// <para>
    /// <b>An enrolled second factor is honored.</b> This is the issuance an app-level sign-in that
    /// proves no factor (external login) mints through, so it runs the second-factor challenge
    /// (<see cref="ChallengeSecondFactorAsync"/>) with no code first, exactly as
    /// <see cref="SignInVerifiedEmailOwnerAsync"/> does: an account with an enrolled factor is refused
    /// with <c>Authentication.TwoFactorRequired</c> and no session is opened. With no
    /// <see cref="ITwoFactorAuthenticator"/> the challenge answers <see cref="TwoFactorOutcome.NotEnrolled"/>
    /// at no cost, so a host that has not adopted two-factor is unaffected.
    /// </para>
    /// </summary>
    /// <param name="user">The authenticated user.</param>
    /// <param name="ipAddress">Optional client IP recorded on the new session.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the new session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The token pair, or the refusal.</returns>
    protected async Task<Result<AuthenticationResponse>> IssueTokensAsync(
        TUser user,
        string? ipAddress = null,
        string? userAgent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.IsServiceAccount)
        {
            var secondFactor = await ChallengeSecondFactorAsync(user.Id, code: null, cancellationToken).ConfigureAwait(false);
            if (secondFactor.IsFailure)
            {
                return Result.Failure<AuthenticationResponse>(secondFactor.Errors);
            }

            if (secondFactor.Value != TwoFactorOutcome.NotEnrolled)
            {
                return Result.Failure<AuthenticationResponse>(TwoFactorErrors.TwoFactorRequired(nameof(IssueTokensAsync)));
            }
        }

        return await IssueTokensCoreAsync(user, ipAddress, userAgent, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The issuance itself, for the framework's own sign-in paths that have already settled the
    /// second factor for this request (password sign-in, registration of a new account, a sign-in
    /// link, a passkey). Refuses a service account.
    /// </summary>
    /// <param name="user">The authenticated user.</param>
    /// <param name="ipAddress">Optional client IP recorded on the new session.</param>
    /// <param name="userAgent">Optional client user-agent recorded on the new session.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The token pair, or the service-account refusal.</returns>
    private Task<Result<AuthenticationResponse>> IssueTokensCoreAsync(
        TUser user,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        if (user.IsServiceAccount)
        {
            return Task.FromResult(Result.Failure<AuthenticationResponse>(
                Error.Unauthorized("Auth.InvalidCredentials", "Invalid email or password.", nameof(IssueTokensAsync))));
        }

        return sessionIssuer.IssueAsync(
            user.Id,
            sessionId => CreateAccessTokenForSession(user, sessionId),
            ipAddress,
            userAgent,
            cancellationToken);
    }

    /// <summary>
    /// Whether an account with this email already exists. The app decides whether soft-deleted
    /// accounts count (e.g. <c>ignoreQueryFilters: true</c> blocks re-registration of an erased email).
    /// </summary>
    protected abstract Task<bool> EmailExistsAsync(Email? email, CancellationToken cancellationToken);

    /// <summary>Creates the app's <c>User</c> via its domain factory (default role, profile fields).</summary>
    protected abstract Result<TUser> CreateUser(RegisterRequest request, byte[] passwordHash, byte[] passwordSalt);

    /// <summary>
    /// Gives a new account with no stored language the language the registration request was made
    /// in (ADR-027). The confirmation email is composed later by an internal command, outside this
    /// request, in the recipient's STORED culture; without one it falls back to the default, so a user
    /// who registered from the Spanish UI would get the email in English. A user that does not implement
    /// <see cref="IUserPreferences"/>, or whose <c>CreateUser</c> already set a culture, is left as is.
    /// </summary>
    private static Result SeedRegistrationCulture(TUser user)
    {
        if (user is not IUserPreferences preferences || preferences.PreferredCulture is not null || RequestCulture() is not { } culture)
        {
            return Result.Success();
        }

        return preferences.UpdatePreferences(culture, preferences.PreferredTheme);
    }

    /// <summary>
    /// The request's UI culture (set by request localization from the caller's culture cookie or
    /// Accept-Language), resolved to the closest supported culture, or null when there is nothing worth
    /// storing: the invariant culture, the pseudo-locale (a test aid, never a stored preference), or a
    /// culture that resolves to the default, which an email without a stored culture already speaks.
    /// The default stays unstored so an account that never chose a language reads as having no preference.
    /// </summary>
    private static string? RequestCulture()
    {
        var name = CultureInfo.CurrentUICulture.Name;
        if (string.IsNullOrEmpty(name) || SupportedCultures.IsPseudoLocale(name))
        {
            return null;
        }

        var resolved = SupportedCultures.ResolveClosest(name);
        return string.Equals(resolved, SupportedCultures.Default, StringComparison.Ordinal) ? null : resolved;
    }

    /// <summary>Mints the access token with the app's claim set and display-name choice.</summary>
    protected abstract string CreateAccessToken(TUser user);

    /// <summary>
    /// Mints the access token for a specific refresh session, so the token can name the device it
    /// belongs to (the standard <c>sid</c> claim).
    /// </summary>
    /// <remarks>
    /// The default stamps the claim without the app hook participating: the issuer arms
    /// <see cref="TokenService"/> for the duration of the <see cref="CreateAccessToken"/> call
    /// (<see cref="IAuthSessionIssuer.MintForSession(Guid, string?, DateTimeOffset?, Func{string})"/>), and the wrapper appends <c>sid</c>, plus
    /// <c>mfa</c> when this request verified a second factor and <c>auth_time</c> (the sign-in instant, carried
    /// over unchanged on a refresh), to whatever claim set the app passed.
    /// Doing it there rather than by changing <see cref="CreateAccessToken"/>'s signature is what makes
    /// the claims additive: every existing subclass keeps compiling and emits them with no edit.
    /// Override this method instead of relying on the wrapper if an app mints from its own
    /// token-service reference.
    /// </remarks>
    /// <param name="user">The authenticated user.</param>
    /// <param name="sessionId">The refresh session the token is being minted for.</param>
    /// <returns>The signed access token.</returns>
    protected virtual string CreateAccessTokenForSession(TUser user, Guid sessionId) =>
        sessionIssuer.MintForSession(sessionId, _multiFactorMethod, _authenticatedAt, () => CreateAccessToken(user));

    /// <summary>
    /// The email-confirmation sign-in gate. Off unless the host both supplied
    /// <see cref="EmailConfirmationSettings"/> with <c>RequireConfirmedEmail</c> set AND the app's
    /// <c>User</c> implements <see cref="IEmailConfirmableUser"/>, so adopting the token workflow
    /// without flipping the flag changes nothing about who can sign in.
    /// </summary>
    /// <param name="untrackedUser">The candidate whose password has just been proved.</param>
    /// <returns>A success result, or the <c>Authentication.EmailNotConfirmed</c> failure.</returns>
    protected virtual Result CheckEmailConfirmed(TUser untrackedUser)
    {
        if (emailConfirmationSettings?.Value.RequireConfirmedEmail != true)
        {
            return Result.Success();
        }

        return untrackedUser is IEmailConfirmableUser { IsEmailConfirmed: false }
            ? Result.Failure(EmailConfirmationErrors.EmailNotConfirmed(nameof(LoginAsync)))
            : Result.Success();
    }

    /// <summary>
    /// Runs the second-factor challenge for a candidate whose password has just been proved.
    /// </summary>
    /// <remarks>
    /// The authenticator is the constructor's <c>twoFactor</c> argument when one was passed, otherwise
    /// the one <see cref="AuthenticationValidators.TwoFactor"/> carries (set when the host called
    /// <c>AddTwoFactorAuthentication</c>). With neither there is no challenge and no extra query: the
    /// method answers <see cref="TwoFactorOutcome.NotEnrolled"/> outright, which is what keeps the
    /// feature free for an app that has not adopted it.
    /// </remarks>
    /// <param name="userId">The candidate account.</param>
    /// <param name="code">The second-factor code the caller supplied, if any.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>How the challenge was satisfied, or the two-factor failure.</returns>
    protected virtual Task<Result<TwoFactorOutcome>> ChallengeSecondFactorAsync(
        UserIdentifierType userId,
        string? code,
        CancellationToken cancellationToken) =>
        (twoFactor ?? validators.TwoFactor) is not { } authenticator
            ? Task.FromResult(Result.Success(TwoFactorOutcome.NotEnrolled))
            : authenticator.ChallengeAsync(userId, code, cancellationToken);

    /// <summary>
    /// Runs the second-factor challenge and counts a wrong code against the account exactly like a
    /// wrong password, so the lockout at the top of <see cref="LoginAsync"/> throttles code guessing
    /// per account. A missing code (<see cref="TwoFactorErrors.TwoFactorRequiredCode"/>) is the
    /// ordinary first leg of the challenge and is not counted.
    /// </summary>
    /// <param name="userId">The account that passed the password check.</param>
    /// <param name="request">The login request (email for the counter, the presented code).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The challenge result, unchanged.</returns>
    private async Task<Result<TwoFactorOutcome>> ChallengeSecondFactorCountingFailuresAsync(
        UserIdentifierType userId,
        LoginRequest request,
        CancellationToken cancellationToken)
    {
        var secondFactor = await ChallengeSecondFactorAsync(userId, request.TwoFactorCode, cancellationToken)
            .ConfigureAwait(false);
        if (secondFactor.IsFailure && secondFactor.Errors.Any(e => e.Code == TwoFactorErrors.TwoFactorInvalidCode))
        {
            await loginProtection.IncrementFailedAttemptsAsync(request.Email, cancellationToken).ConfigureAwait(false);
        }

        return secondFactor;
    }

    /// <summary>
    /// Maps a challenge outcome onto the value the <c>mfa</c> claim carries, or null when nothing was
    /// challenged and the token should carry no claim at all.
    /// </summary>
    /// <param name="outcome">How the challenge was satisfied.</param>
    /// <returns>The claim value, or <see langword="null"/>.</returns>
    private static string? MultiFactorMethodFor(TwoFactorOutcome outcome) => outcome switch
    {
        TwoFactorOutcome.VerifiedTotp => AuthClaimTypes.MultiFactorMethodTotp,
        TwoFactorOutcome.VerifiedRecoveryCode => AuthClaimTypes.MultiFactorMethodRecoveryCode,
        TwoFactorOutcome.NotEnrolled => null,

        // An outcome this method has not been taught about must not silently mint an mfa claim: an
        // unknown value means the enum grew and this map did not.
        _ => null,
    };

    /// <summary>Extra login gate on the untracked candidate (default: none). Failures are returned as-is.</summary>
    protected virtual Task<Result> ValidateLoginCandidateAsync(TUser untrackedUser, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success());

    /// <summary>Extra refresh gate on the fetched user (default: none). Failures are returned as-is.</summary>
    protected virtual Task<Result> ValidateRefreshCandidateAsync(TUser user, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success());

    /// <summary>
    /// Post-commit registration side-effect; returns the instance the first access token is minted
    /// from (default: the tracked user unchanged).
    /// </summary>
    protected virtual Task<TUser> OnUserRegisteredAsync(TUser user, CancellationToken cancellationToken) =>
        Task.FromResult(user);

    /// <summary>
    /// The error returned when the refresh token's user no longer exists. Default: 401 Unauthorized
    /// (a token for a vanished user is indistinguishable from an invalid token); override to return
    /// 404 where the app's public contract already promises NotFound.
    /// </summary>
    protected virtual Error CreateRefreshUserMissingError() =>
        Error.Unauthorized("Auth.InvalidToken", "User not found.", nameof(RefreshTokenAsync));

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
    /// costs what verifying the most expensive record the hasher can have stored costs (for the shipped
    /// hasher, the larger of its current and legacy work factors), so an unknown address costs the
    /// same as an account still on an older record. A verification against fixed decoy material would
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

    /// <summary>
    /// The registration conflict, returned both by the up-front email check and by the
    /// unique-index race recovery in <see cref="RegisterAsync"/> so the two paths are
    /// indistinguishable to the caller.
    /// </summary>
    private static Result<AuthenticationResponse> EmailAlreadyExistsFailure() =>
        Result.Failure<AuthenticationResponse>(
            Error.Conflict(AuthErrorCodes.EmailAlreadyExists, "An account with this email already exists.", nameof(RegisterAsync)));
}

/// <summary>
/// Source-generated log messages for <see cref="AuthenticationServiceBase{TUser}"/>. A separate
/// non-generic companion so the public base does not have to be partial.
/// </summary>
internal static partial class AuthenticationServiceLog
{
    /// <summary>How many hex characters of the address hash a sign-in log line carries (48 bits).</summary>
    private const int EmailLogHashLength = 12;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Password rehash for user {UserId} was refused by the aggregate ({ErrorCodes}); the sign-in is unaffected and the stored hash is unchanged")]
    internal static partial void PasswordRehashRejected(ILogger logger, UserIdentifierType userId, string errorCodes);

    // A truncated hash of the normalized address, never the address itself.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Password sign-in failed ({Outcome}) for address hash {EmailHash}")]
    internal static partial void SignInFailed(ILogger logger, string outcome, string emailHash);

    /// <summary>
    /// The address as it may appear in a log: the first <see cref="EmailLogHashLength"/> hex characters
    /// of the SHA-256 of the address normalized the way the <see cref="Email"/> value object normalizes
    /// it (a malformed address falls back to trim and lowercase), the same digest the login-protection
    /// counters key on, so the two log streams correlate. A 48-bit prefix matches too many addresses
    /// to name one.
    /// </summary>
    /// <param name="email">The address from the request.</param>
    /// <returns>Twelve uppercase hex characters.</returns>
    internal static string EmailLogHash(string? email)
    {
        string normalized;
        if (string.IsNullOrWhiteSpace(email))
        {
            normalized = string.Empty;
        }
        else
        {
#pragma warning disable CA1308 // Matches Email's own RFC 5321 lowercase normalization.
            normalized = Email.Create(email).TryGetValue(out var parsed) ? parsed.Value : email.Trim().ToLowerInvariant();
#pragma warning restore CA1308
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..EmailLogHashLength];
    }
}

/// <summary>
/// OpenTelemetry instrument for password sign-in outcomes. A host exports it by registering the
/// <see cref="MeterName"/> meter; the Aspire service defaults (<c>ConfigureOpenTelemetry</c>) already
/// do. The meter name is duplicated as a literal in MMCA.Common.Aspire because that package has no
/// reference to Application. Tags carry only the low-cardinality outcome: never an address, a user id
/// or a client IP.
/// </summary>
internal static class AuthSignInMetrics
{
    /// <summary>OpenTelemetry meter name for sign-in metrics.</summary>
    internal const string MeterName = "MMCA.Common.Auth";

    /// <summary>The credentials verified and a token pair was issued.</summary>
    internal const string Success = "success";

    /// <summary>
    /// Unknown address (or an account that vanished between the two reads), wrong password, no password
    /// credential, a service account, or a request that failed validation.
    /// </summary>
    internal const string InvalidCredentials = "invalid_credentials";

    /// <summary>The account is in a lockout window.</summary>
    internal const string LockedOut = "locked_out";

    /// <summary>The password verified and the account needs a second factor the caller did not supply.</summary>
    internal const string SecondFactorRequired = "second_factor_required";

    /// <summary>The password verified and the supplied second factor did not.</summary>
    internal const string SecondFactorFailed = "second_factor_failed";

    /// <summary>The password verified and the address is not confirmed.</summary>
    internal const string EmailNotConfirmed = "email_not_confirmed";

    /// <summary>The password verified and the app gate (or the issuance) refused the account.</summary>
    internal const string Rejected = "rejected";

    /// <summary>
    /// This assembly's <see cref="MeterName"/> meter instance, shared with <see cref="AuthSecurityMetrics"/>.
    /// </summary>
    internal static readonly Meter Meter = new(MeterName);

    /// <summary>Password sign-in attempts, one per <c>LoginAsync</c> call, tagged by <c>outcome</c>.</summary>
    internal static readonly Counter<long> SignIns = Meter.CreateCounter<long>(
        "mmca.auth.signin",
        unit: "{attempt}",
        description: "Count of password sign-in attempts, tagged by outcome.");

    /// <summary>
    /// The outcome of a failed second-factor challenge: <see cref="SecondFactorRequired"/> when no code
    /// was supplied, <see cref="SecondFactorFailed"/> for anything else (a wrong code, a replay, a
    /// redemption that could not be persisted).
    /// </summary>
    /// <param name="errors">The challenge's errors.</param>
    /// <returns>The outcome tag value.</returns>
    internal static string ForSecondFactorFailure(IEnumerable<Error> errors) =>
        errors.Any(e => e.Code == TwoFactorErrors.TwoFactorRequiredCode) ? SecondFactorRequired : SecondFactorFailed;

    /// <summary>Records one sign-in attempt with the given outcome.</summary>
    /// <param name="outcome">One of the outcome constants on this type.</param>
    internal static void Record(string outcome) =>
        SignIns.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
}

/// <summary>
/// The refresh-token reuse counter on the <see cref="AuthSignInMetrics.MeterName"/> meter, beside
/// <c>mmca.auth.signin</c>. The same meter name also carries <c>mmca.auth.lockout</c> (recorded by the
/// Infrastructure login protection) and <c>mmca.auth.admin_action</c> (recorded by the API
/// administration controllers), each declared in the assembly that records it, so an exporter
/// subscribed to the name sees all four. No tag: never an address, a user id or a client IP.
/// </summary>
internal static class AuthSecurityMetrics
{
    /// <summary>A presented refresh token had already been rotated, so its whole family was revoked (BR-206).</summary>
    internal static readonly Counter<long> RefreshReuse = AuthSignInMetrics.Meter.CreateCounter<long>(
        "mmca.auth.refresh_reuse",
        unit: "{event}",
        description: "Count of refresh-token reuse detections.");

    /// <summary>Records one refresh-token reuse detection.</summary>
    internal static void RecordRefreshReuse() => RefreshReuse.Add(1);
}
