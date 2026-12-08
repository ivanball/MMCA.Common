using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.EmailConfirmation;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Users;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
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
public abstract partial class AuthenticationServiceBase<TUser>(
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

    /// <summary>
    /// Whether an account with this email already exists. The app decides whether soft-deleted
    /// accounts count (e.g. <c>ignoreQueryFilters: true</c> blocks re-registration of an erased email).
    /// </summary>
    protected abstract Task<bool> EmailExistsAsync(Email? email, CancellationToken cancellationToken);

    /// <summary>Creates the app's <c>User</c> via its domain factory (default role, profile fields).</summary>
    protected abstract Result<TUser> CreateUser(RegisterRequest request, byte[] passwordHash, byte[] passwordSalt);

    /// <summary>Mints the access token with the app's claim set and display-name choice.</summary>
    protected abstract string CreateAccessToken(TUser user);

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
