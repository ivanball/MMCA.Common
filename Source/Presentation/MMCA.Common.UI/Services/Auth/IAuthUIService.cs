using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.UI.Services.Auth;

/// <summary>
/// Client-side authentication operations that coordinate token storage, HTTP calls to the
/// <c>auth/*</c> WebAPI endpoints, and Blazor auth-state notifications.
/// <para>
/// Every call that talks to the API returns a <see cref="Result"/> carrying the server's own
/// errors, so the failure travels with the call instead of on a <c>LastError</c> property that the
/// next call would overwrite. Pages render it with
/// <c>MMCA.Common.UI.Common.ResultUiExtensions</c>.
/// </para>
/// </summary>
public interface IAuthUIService
{
    /// <summary>Authenticates the user and stores tokens.</summary>
    Task<Result<AuthenticationResponse>> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default);

    /// <summary>Registers a new user account, stores tokens, and returns the response.</summary>
    Task<Result<AuthenticationResponse>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Exchanges a single-use OAuth completion code (carried in the redirect URL) for the
    /// authentication token pair via <c>auth/oauth/exchange</c>, stores the tokens, and notifies
    /// auth state. Keeps tokens out of the address bar.
    /// <para>
    /// An account with a second factor is refused with <c>Authentication.TwoFactorRequired</c>, and nothing is
    /// stored. The caller asks for the code and calls again with the same <paramref name="code"/> and
    /// <paramref name="codeVerifier"/>. A wrong code (<c>Authentication.TwoFactorInvalid</c>), a lockout and a
    /// failed call can be tried again; any other refusal ends the sign-in.
    /// </para>
    /// </summary>
    /// <param name="code">The single-use completion code.</param>
    /// <param name="codeVerifier">
    /// The proof-key verifier kept with the attempt (<c>OAuthFlowStateStore.FindCodeVerifierAsync</c>), required when the
    /// sign-in was started with its S256 challenge (the native heads); <see langword="null"/> for a flow started without one.
    /// </param>
    /// <param name="twoFactorCode">The code from the authenticator app or a recovery code, or <see langword="null"/> on the first call.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<Result<AuthenticationResponse>> ExchangeOAuthCodeAsync(string code, string? codeVerifier, string? twoFactorCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Signs out this device: revokes this device's server-side refresh session through
    /// <c>auth/revoke/current</c> and clears local token storage, leaving the account signed in on its
    /// other devices (<see cref="RevokeAllSessionsAsync"/> is the sign-out everywhere). Deliberately
    /// returns no <see cref="Result"/>: the local sign-out happens whatever the server answered,
    /// because a user who asked to leave must never be kept signed in by a failed network call.
    /// </summary>
    Task LogoutAsync();

    /// <summary>Changes the authenticated user's password via the <c>auth/password</c> endpoint.</summary>
    Task<Result> ChangePasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests a password-reset email via the anonymous <c>auth/forgot-password</c> endpoint. The
    /// endpoint answers 202 for every well-formed address (anti-enumeration), so a success means
    /// "accepted", never "an account exists".
    /// </summary>
    Task<Result> RequestPasswordResetAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes a password reset via the anonymous <c>auth/reset-password</c> endpoint. An invalid,
    /// expired, or already-consumed token comes back as a failure carrying the server's generic
    /// message.
    /// </summary>
    Task<Result> ResetPasswordAsync(string email, string token, string newPassword, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the caller's signed-in devices (live refresh sessions, newest first) via
    /// <c>auth/my-sessions</c>. Exactly one row can carry
    /// <see cref="RefreshSessionSummaryResponse.IsCurrent"/>, resolved server-side from the access
    /// token's <c>sid</c> claim.
    /// </summary>
    Task<Result<IReadOnlyList<RefreshSessionSummaryResponse>>> GetSessionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the caller's sign-in history via <c>auth/my-sign-ins</c>: one row per sign-in however
    /// often it refreshed, ended ones included with how they ended, newest first, at most 50. The
    /// caller's own sign-in carries <see cref="SignInSummaryResponse.IsCurrent"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sign-ins, or the API's own refusal.</returns>
    Task<Result<IReadOnlyList<SignInSummaryResponse>>> GetSignInsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Signs one device out via <c>auth/revoke/{sessionId}</c>. Another account's session id (or a
    /// nonexistent one) answers 404, which arrives as an <see cref="ErrorType.NotFound"/> failure;
    /// a session whose sign-in already ended answers the same 404.
    /// </summary>
    /// <param name="sessionId">The session to revoke.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<Result> RevokeSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Signs out of every device via <c>auth/revoke</c> and returns the server's answer. Unlike
    /// <see cref="LogoutAsync"/> this reports a failed revoke instead of hiding it, and on failure
    /// leaves the local session in place so the caller can say so and let the user retry. On success
    /// it also performs the local sign-out <see cref="LogoutAsync"/> does.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The outcome of the server-side revoke.</returns>
    Task<Result> RevokeAllSessionsAsync(CancellationToken cancellationToken = default);
}
