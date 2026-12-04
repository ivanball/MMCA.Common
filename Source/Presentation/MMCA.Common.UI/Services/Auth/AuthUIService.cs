using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Passkeys;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.Http;
using MMCA.Common.UI.Services.Api;
using MMCA.Common.UI.Services.Auth.Devices;
using MMCA.Common.UI.Services.Auth.Tokens;
using MMCA.Common.UI.Services.Capabilities.DeviceStorage;
using MMCA.Common.UI.Services.Capabilities.Notifications;

namespace MMCA.Common.UI.Services.Auth;

/// <summary>
/// Implements <see cref="IAuthUIService"/> by calling the WebAPI <c>auth/*</c> endpoints,
/// persisting tokens via <see cref="ITokenStorageService"/>, and pushing auth-state changes
/// through <see cref="JwtAuthenticationStateProvider"/> so Blazor's <c>AuthorizeView</c> reacts instantly.
/// <para>
/// Failures come back as <see cref="Result"/> values read from the API's Problem Details payload
/// (<see cref="ProblemDetailsResultReader"/>), so the caller sees the server's own error text and
/// <see cref="ErrorType"/>. Storing tokens can also fail locally when JS interop is unavailable
/// (SSR prerender, a render-mode transition); that is reported as
/// <see cref="TokenStorageUnavailableCode"/> rather than swallowed into a null.
/// </para>
/// </summary>
/// <param name="httpClientFactory">Factory for the named <c>"APIClient"</c> HttpClient.</param>
/// <param name="tokenStorageService">Store the access/refresh tokens are persisted in.</param>
/// <param name="authStateProvider">Blazor's auth-state provider, notified on sign-in and sign-out.</param>
/// <param name="pushRegistration">Native push registration, unregistered on sign-out (ADR-044).</param>
/// <param name="localCache">
/// Optional device-local document cache (offline list snapshots), wiped on sign-out. Snapshots are
/// written in plaintext, survive process restarts, and are keyed by surface rather than by user, so
/// leaving them behind would show the previous account's rows to whoever signs in next on this
/// device the first time the network is unavailable.
/// </param>
/// <param name="deviceMetadataReporter">
/// Optional per-session device reporter, called best-effort after every sign-in
/// (<see cref="IDeviceMetadataReporter"/>). The registered default is a
/// no-op; the MAUI package replaces it. Its wait is bounded and its failures are logged and swallowed,
/// so it can never fail or hold up a sign-in.
/// </param>
/// <param name="logger">Optional logger for a failed device report.</param>
public sealed class AuthUIService(
    IHttpClientFactory httpClientFactory,
    ITokenStorageService tokenStorageService,
    AuthenticationStateProvider authStateProvider,
    IPushRegistrationService pushRegistration,
    ILocalCacheStore? localCache = null,
    IDeviceMetadataReporter? deviceMetadataReporter = null,
    ILogger<AuthUIService>? logger = null) : IAuthUIService, ISignInLinkUIService, IPasskeyUIService
{
    /// <summary>
    /// Error code reported when the authentication succeeded but the tokens could not be persisted
    /// because JS interop was not available (SSR prerender or a render-mode transition).
    /// </summary>
    public const string TokenStorageUnavailableCode = "Auth.TokenStorageUnavailable";

    /// <summary>
    /// Error code reported when the API answered 2xx with no usable access token, which no live
    /// server does; it means the response shape drifted.
    /// </summary>
    public const string MissingAccessTokenCode = "Auth.MissingAccessToken";

    private const string ApiClientName = "APIClient";
    private const string RevokeCurrentPath = "auth/revoke/current";
    private const string ViewAsEndPath = "auth/view-as/end";

    /// <summary>
    /// How long each remote step of a sign-out (the push unregister, the token read that may refresh,
    /// the server-side revoke) may take before the sign-out moves on without it. Settable by tests only.
    /// </summary>
    internal TimeSpan LogoutStepTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    public Task<Result<AuthenticationResponse>> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default) =>
        AuthenticateAsync("auth/login", request, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Behind the email gate the API answers <c>202 Accepted</c> (account created, confirmation pending,
    /// no session); that comes back as a success carrying <see cref="RegistrationOutcome.ConfirmationPending"/>,
    /// with nothing stored and no sign-in.
    /// </remarks>
    public Task<Result<AuthenticationResponse>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken = default) =>
        AuthenticateAsync("auth/register", request, cancellationToken, allowConfirmationPending: true);

    /// <inheritdoc />
    public Task<Result<AuthenticationResponse>> ExchangeOAuthCodeAsync(string code, string? codeVerifier, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return Task.FromResult(Result.Failure<AuthenticationResponse>(
                Error.Validation("Auth.OAuth.MissingCode", "Authentication failed: missing exchange code.")));
        }

        return AuthenticateAsync("auth/oauth/exchange", new OAuthCodeExchangeRequest(code) { CodeVerifier = codeVerifier }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task LogoutAsync()
    {
        try
        {
            await UnregisterPushAsync();

            // Best-effort revoke on the server side. Awaited, but it never fails: the local sign-out
            // in the finally runs whatever happened, so a dropped connection or a throwing refresh
            // cannot strand a user inside a session they asked to leave. The token read (which may
            // refresh a stale token, so the revoke is not refused as a 401) and the revoke are each
            // bounded by LogoutStepTimeout rather than the client's 90 s HttpClient.Timeout, so a hung
            // backend cannot hold the sign-out.
            var accessToken = await ReadAccessTokenForRevokeAsync();
            if (!string.IsNullOrWhiteSpace(accessToken))
            {
                using var revokeTimeout = new CancellationTokenSource(LogoutStepTimeout);

                // A view-as token (ADR-137; a Server circuit holds one while the view-as overlay is live)
                // is refused on auth/revoke/current, and must never revoke a session of the viewed
                // account. The exempt end endpoint ends the view instead, so the token is dead before the
                // local sign-out clears the cookies and the overlay.
                if (IsViewAsToken(accessToken))
                {
                    await TryPostWithBearerAsync(ViewAsEndPath, accessToken, revokeTimeout.Token);
                }
                else
                {
                    await TryRevokeAsync(accessToken, revokeTimeout.Token);
                }
            }
        }
        finally
        {
            await SignOutLocallyAsync();
        }
    }

    /// <summary>
    /// The bearer a sign-out revokes with, read within <see cref="LogoutStepTimeout"/>. Best effort:
    /// a read that throws or does not finish in time answers <see langword="null"/>, so the revoke is
    /// skipped and the local sign-out still runs.
    /// </summary>
    private async Task<string?> ReadAccessTokenForRevokeAsync()
    {
        using var timeout = new CancellationTokenSource(LogoutStepTimeout);
        try
        {
            return await tokenStorageService.GetAccessTokenAsync().WaitAsync(timeout.Token);
        }
#pragma warning disable CA1031 // Do not catch general exception types: the revoke is best-effort
        catch
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// Best-effort <c>POST auth/revoke/current</c> with <paramref name="accessToken"/> set by hand,
    /// never failing the caller: it ends only the session that token belongs to, so the account stays
    /// signed in on its other devices. Shared by sign-out and by the login path that cannot store the
    /// session it was just issued, so the two revokes cannot drift.
    /// </summary>
    private Task TryRevokeAsync(string accessToken, CancellationToken cancellationToken) =>
        TryPostWithBearerAsync(RevokeCurrentPath, accessToken, cancellationToken);

    /// <summary>
    /// Best-effort bodiless POST to <paramref name="path"/> with <paramref name="accessToken"/> set by
    /// hand, never failing the caller.
    /// </summary>
    private async Task TryPostWithBearerAsync(string path, string accessToken, CancellationToken cancellationToken)
    {
        using var httpClient = httpClientFactory.CreateClient(ApiClientName);
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        try
        {
            using var response = await httpClient.PostAsync(new Uri(path, UriKind.Relative), content: null, cancellationToken);
        }
#pragma warning disable CA1031 // Do not catch general exception types: the call is best-effort
        catch
#pragma warning restore CA1031
        {
            // Ignore errors: the caller clears local state whatever the server answered.
        }
    }

    /// <summary>
    /// Whether <paramref name="accessToken"/> is a view-as token (it carries the
    /// <see cref="AuthClaimTypes.ViewAsActor"/> claim). An opaque or unreadable token is not.
    /// </summary>
    private static bool IsViewAsToken(string accessToken)
    {
        try
        {
            var handler = new JwtSecurityTokenHandler();
            return handler.CanReadToken(accessToken)
                && handler.ReadJwtToken(accessToken).Claims.Any(claim => string.Equals(claim.Type, AuthClaimTypes.ViewAsActor, StringComparison.Ordinal));
        }
#pragma warning disable CA1031 // Do not catch general exception types: a token that does not parse is simply not a view-as token
        catch
#pragma warning restore CA1031
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<Result> RevokeAllSessionsAsync(CancellationToken cancellationToken = default)
    {
        var result = await HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = await CreateAuthenticatedClientAsync();
                using var response = await httpClient.PostAsync(
                    new Uri("auth/revoke", UriKind.Relative), content: null, cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync(response, cancellationToken);
            },
            cancellationToken);

        if (result.IsSuccess)
        {
            // Same order as LogoutAsync: the push unregister first, while the access token still
            // authenticates the Devices DELETE, then the local sign-out.
            await UnregisterPushAsync();
            await SignOutLocallyAsync();
        }

        return result;
    }

    /// <inheritdoc />
    public Task<Result> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = await CreateAuthenticatedClientAsync();
                var request = new ChangePasswordRequest(currentPassword, newPassword);
                using var response = await httpClient.PutAsJsonAsync(
                    new Uri("auth/password", UriKind.Relative), request, cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync(response, cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result> RequestPasswordResetAsync(string email, CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                // Anonymous endpoint: no bearer header is attached, matching LoginAsync/RegisterAsync. A
                // signed-in caller must not have the reset bound to their current session either.
                using var httpClient = httpClientFactory.CreateClient(ApiClientName);
                using var request = AnonymousApiRequest.PostJson("auth/forgot-password", new ForgotPasswordRequest(email));
                using var response = await httpClient.SendAsync(request, cancellationToken);

                // The endpoint answers 202 for every well-formed address, so a failure here is a
                // malformed request or an outage, never a signal about whether the account exists.
                return await ProblemDetailsResultReader.ReadAsync(response, cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result> RequestSignInLinkAsync(string email, CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                // Anonymous endpoint that answers 202 for every well-formed address, like forgot-password.
                using var httpClient = httpClientFactory.CreateClient(ApiClientName);
                using var request = AnonymousApiRequest.PostJson("auth/sign-in-link", new SendSignInLinkRequest(email));
                using var response = await httpClient.SendAsync(request, cancellationToken);

                return await ProblemDetailsResultReader.ReadAsync(response, cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<AuthenticationResponse>> RedeemSignInLinkAsync(
        string email,
        string token,
        bool acceptedTerms,
        CancellationToken cancellationToken = default) =>
        AuthenticateAsync(
            "auth/sign-in-link/redeem",
            new RedeemSignInLinkRequest(email, token, acceptedTerms),
            cancellationToken);

    /// <inheritdoc />
    public Task<Result> ResetPasswordAsync(
        string email,
        string token,
        string newPassword,
        CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = httpClientFactory.CreateClient(ApiClientName);
                using var request = AnonymousApiRequest.PostJson(
                    "auth/reset-password", new ResetPasswordRequest(email, token, newPassword));
                using var response = await httpClient.SendAsync(request, cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync(response, cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<IReadOnlyList<RefreshSessionSummaryResponse>>> GetSessionsAsync(
        CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = await CreateAuthenticatedClientAsync();
                using var response = await httpClient.GetAsync(
                    new Uri("auth/my-sessions", UriKind.Relative), cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync<IReadOnlyList<RefreshSessionSummaryResponse>>(
                    response, cancellationToken: cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<IReadOnlyList<SignInSummaryResponse>>> GetSignInsAsync(
        CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = await CreateAuthenticatedClientAsync();
                using var response = await httpClient.GetAsync(
                    new Uri("auth/my-sign-ins", UriKind.Relative), cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync<IReadOnlyList<SignInSummaryResponse>>(
                    response, cancellationToken: cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result> RevokeSessionAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = await CreateAuthenticatedClientAsync();
                var url = $"auth/revoke/{sessionId}";

                // The endpoint answers 204, so the non-generic reader is the right one: asking for a
                // value here would turn every success into an "empty response" failure.
                using var response = await httpClient.PostAsync(new Uri(url, UriKind.Relative), content: null, cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync(response, cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<PasskeyOptionsResponse>> BeginRegistrationAsync(CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = await CreateAuthenticatedClientAsync();
                using var response = await httpClient.PostAsync(
                    new Uri("auth/passkeys/register/options", UriKind.Relative), content: null, cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync<PasskeyOptionsResponse>(response, cancellationToken: cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<PasskeyResponse>> CompleteRegistrationAsync(PasskeyRegisterRequest request, CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = await CreateAuthenticatedClientAsync();
                using var response = await httpClient.PostAsJsonAsync(
                    new Uri("auth/passkeys/register", UriKind.Relative), request, cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync<PasskeyResponse>(response, cancellationToken: cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<IReadOnlyList<PasskeyResponse>>> ListAsync(CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = await CreateAuthenticatedClientAsync();
                using var response = await httpClient.GetAsync(new Uri("auth/passkeys", UriKind.Relative), cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync<IReadOnlyList<PasskeyResponse>>(response, cancellationToken: cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<PasskeyResponse>> RenameAsync(Guid id, string name, CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = await CreateAuthenticatedClientAsync();
                using var response = await httpClient.PatchAsJsonAsync(
                    new Uri($"auth/passkeys/{id}", UriKind.Relative), new PasskeyRenameRequest(name), cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync<PasskeyResponse>(response, cancellationToken: cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = await CreateAuthenticatedClientAsync();

                // 204 on success, so the non-generic reader (the RevokeSessionAsync precedent).
                using var response = await httpClient.DeleteAsync(new Uri($"auth/passkeys/{id}", UriKind.Relative), cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync(response, cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<PasskeyOptionsResponse>> BeginSignInAsync(CancellationToken cancellationToken = default) =>
        HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                // Anonymous, like login: no bearer header, so a stale session cannot ride along.
                using var httpClient = httpClientFactory.CreateClient(ApiClientName);
                using var request = AnonymousApiRequest.Post("auth/passkeys/signin/options", content: null);
                using var response = await httpClient.SendAsync(request, cancellationToken);
                return await ProblemDetailsResultReader.ReadAsync<PasskeyOptionsResponse>(response, cancellationToken: cancellationToken);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<AuthenticationResponse>> SignInAsync(PasskeySignInRequest request, CancellationToken cancellationToken = default) =>
        AuthenticateAsync("auth/passkeys/signin", request, cancellationToken);

    /// <summary>
    /// The shared body of login, register and OAuth exchange: post the credential, read the token
    /// pair back, persist it, and tell Blazor's auth state about it. Every step that can fail
    /// contributes its own error rather than collapsing into a null.
    /// </summary>
    /// <param name="relativeUrl">The endpoint, relative to the API client.</param>
    /// <param name="request">The credential payload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="allowConfirmationPending">
    /// Whether a <c>202 Accepted</c> means "registered, confirmation pending, no session" (register
    /// only). It is then a success carrying <see cref="RegistrationOutcome.ConfirmationPending"/>, read
    /// without its body and with nothing stored. Every other path keeps treating a token-less success
    /// as <see cref="MissingAccessTokenCode"/>.
    /// </param>
    private async Task<Result<AuthenticationResponse>> AuthenticateAsync(
        string relativeUrl,
        object request,
        CancellationToken cancellationToken,
        bool allowConfirmationPending = false)
    {
        var confirmationPending = false;
        var result = await HttpResultExecutor.ExecuteAsync(
            async () =>
            {
                using var httpClient = httpClientFactory.CreateClient(ApiClientName);
                using var anonymous = AnonymousApiRequest.PostJson(relativeUrl, request);
                using var response = await httpClient.SendAsync(anonymous, cancellationToken);
                if (allowConfirmationPending && response.StatusCode == HttpStatusCode.Accepted)
                {
                    confirmationPending = true;
                    return Result.Success(RegistrationOutcome.ConfirmationPending);
                }

                return await ProblemDetailsResultReader.ReadAsync<AuthenticationResponse>(response, cancellationToken: cancellationToken);
            },
            cancellationToken);

        if (!result.IsSuccess || confirmationPending)
        {
            return result;
        }

        var authentication = result.Value;
        if (string.IsNullOrWhiteSpace(authentication.AccessToken))
        {
            return Result.Failure<AuthenticationResponse>(
                Error.Unexpected(MissingAccessTokenCode, "The sign-in response carried no access token."));
        }

        try
        {
            await tokenStorageService.SetTokensAsync(authentication.AccessToken, authentication.RefreshToken);
        }
        catch (InvalidOperationException exception)
        {
            // JS interop not available (e.g., during render mode transition): the credentials are
            // valid but nothing can hold them, so this is a failure, not a silent no-op. The server
            // already minted a session and the storage took the access token in memory before its
            // cookie write failed, so revoke the one (needs nothing from storage) and then clear the
            // other, or the API client would behave signed in behind a page that reported failure.
            await TryRevokeAsync(authentication.AccessToken, cancellationToken);
            try
            {
                await tokenStorageService.ClearTokensAsync();
            }
            catch (InvalidOperationException)
            {
                // The in-memory token is cleared before the cookie call in every implementation.
            }

            return Result.Failure<AuthenticationResponse>(
                Error.Unexpected(
                    TokenStorageUnavailableCode,
                    "The session could not be stored on this device. Try again.",
                    exception.Message));
        }

        // A new session starts from no list-page search: the provider forgets the previous
        // account's state before it reports the new one (see SignInAsync).
        if (authStateProvider is JwtAuthenticationStateProvider jwtProvider)
        {
            await jwtProvider.SignInAsync(authentication.AccessToken).ConfigureAwait(false);
        }

        // The new session is stored, so the report's bearer names it. Best-effort and bounded.
        await ReportDeviceAsync(cancellationToken);

        return result;
    }

    /// <summary>
    /// Runs the device report (<see cref="IDeviceMetadataReporter"/>) under the shared rules
    /// (<see cref="DeviceMetadataReporting"/>): bounded, and every failure logged and swallowed, so it
    /// cannot affect the sign-in it follows.
    /// </summary>
    private async Task ReportDeviceAsync(CancellationToken cancellationToken)
    {
        if (deviceMetadataReporter is not null)
        {
            await DeviceMetadataReporting.ReportAsync(deviceMetadataReporter, logger, cancellationToken);
        }
    }

    /// <summary>
    /// Native push (ADR-044): drops this device's installation while the access token is still
    /// valid, since the Devices DELETE is authenticated. No-op on web heads. Best-effort: a failure
    /// must never block sign-out, and neither may a hung DELETE, so the wait is bounded by
    /// <see cref="LogoutStepTimeout"/>.
    /// </summary>
    private async Task UnregisterPushAsync()
    {
        using var timeout = new CancellationTokenSource(LogoutStepTimeout);
        try
        {
            await pushRegistration.UnregisterAsync(timeout.Token).WaitAsync(timeout.Token);
        }
#pragma warning disable CA1031 // Do not catch general exception types: unregistration is best-effort
        catch
#pragma warning restore CA1031
        {
            // Ignore errors - we still want to sign out locally.
        }
    }

    /// <summary>
    /// The local half of a sign-out, shared by Logout, Sign out everywhere and an unrefreshable
    /// session: clears the stored tokens and the device-local cache, then lets the
    /// auth state provider forget the list-page state and flip to anonymous.
    /// </summary>
    private async Task SignOutLocallyAsync()
    {
        try
        {
            await tokenStorageService.ClearTokensAsync();
        }
        catch (InvalidOperationException)
        {
            // JS interop not available
        }

        await ClearLocalCacheAsync().ConfigureAwait(false);

        if (authStateProvider is JwtAuthenticationStateProvider jwtProvider)
        {
            await jwtProvider.SignOutAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Creates an APIClient carrying the stored access token. Mirrors
    /// <c>AuthenticatedServiceBase.CreateAuthenticatedClientAsync</c>; this service predates that
    /// base class and cannot inherit it (it is not an entity service and takes a different set of
    /// dependencies).
    /// </summary>
    private async Task<HttpClient> CreateAuthenticatedClientAsync()
    {
        var httpClient = httpClientFactory.CreateClient(ApiClientName);

        var token = await ReadAccessTokenAsync();
        if (!string.IsNullOrWhiteSpace(token))
        {
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // As the base class does: a 401 to this bearer must reach the storage it came from, not the
            // handler's own instance, so it renews (or ends) the session this page holds.
            AuthDelegatingHandler.TrackTokenOwner(token, tokenStorageService);
        }

        return httpClient;
    }

    private async Task<string?> ReadAccessTokenAsync()
    {
        try
        {
            return await tokenStorageService.GetAccessTokenAsync();
        }
        catch (InvalidOperationException)
        {
            // JS interop not available during SSR prerender: proceed without a token and let the
            // API answer 401, which the caller renders like any other failure.
            return null;
        }
    }

    // Wipes the device-local document cache. Best-effort for the same reason the token clear is:
    // a store that cannot be reached (JS interop gone, disk error) must not strand a user inside a
    // session they asked to leave.
    private async Task ClearLocalCacheAsync()
    {
        if (localCache is null)
        {
            return;
        }

        try
        {
            await localCache.ClearAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // JS interop not available (SSR prerender / disconnected circuit).
        }
    }
}
