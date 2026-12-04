using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Common.Settings;
using MMCA.Common.UI.Services.Auth.OAuth;
using MMCA.Common.UI.Services.Capabilities.Auth;

namespace MMCA.Common.UI.Maui.Capabilities.Auth;

/// <summary>
/// MAUI <see cref="IExternalAuthBroker"/> (ADR-043): runs the provider flow in the system
/// browser via <c>WebAuthenticator</c> (providers reject embedded WebViews), captures the
/// single-use completion code from the app's custom-scheme callback, and hands it to the
/// shared <c>/auth/oauth-complete</c> page, which already owns the exchange, token storage,
/// and auth-state refresh. Requires <c>OAuth:MobileRedirectScheme</c> in the head's
/// configuration (also allow-listed server-side via <c>OAuth:AllowedReturnUrlSchemes</c>)
/// plus the platform callback registrations; unset means unavailable and the Login page
/// keeps its web anchor flow.
/// <para>
/// Every attempt logs one start line and the exit it took, with the elapsed time, because the page
/// shows the same message for all of them. The lines carry fixed exit names and the server's error
/// name only: the callback's code and state, and any exception text (a redirect failure quotes the
/// callback URI), stay out.
/// </para>
/// </summary>
public sealed partial class MauiExternalAuthBroker : IExternalAuthBroker
{
    private readonly NavigationManager _navigationManager;
    private readonly IOptions<ApiSettings> _apiSettings;
    private readonly OAuthFlowStateStore _flowState;
    private readonly ILogger<MauiExternalAuthBroker> _logger;
    private readonly string? _callbackScheme;

    /// <summary>Initializes the broker from the head's configuration.</summary>
    public MauiExternalAuthBroker(
        NavigationManager navigationManager,
        IOptions<ApiSettings> apiSettings,
        OAuthFlowStateStore flowState,
        IConfiguration configuration,
        ILogger<MauiExternalAuthBroker> logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        _navigationManager = navigationManager;
        _apiSettings = apiSettings;
        _flowState = flowState;
        _logger = logger;
        _callbackScheme = configuration["OAuth:MobileRedirectScheme"];
    }

    /// <inheritdoc />
    public bool IsAvailable => !string.IsNullOrWhiteSpace(_callbackScheme);

    /// <inheritdoc />
    public async Task<ExternalSignInResult> SignInAsync(string provider, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);

        var started = Stopwatch.GetTimestamp();
        LogStarted(_logger, provider);

        if (!IsAvailable)
        {
            return Exit(provider, "NoCallbackScheme", started, ExternalSignInResult.Failed());
        }

        var apiBase = _apiSettings.Value.ApiEndpoint?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(apiBase))
        {
            return Exit(provider, "NoApiEndpoint", started, ExternalSignInResult.Failed());
        }

        var callbackUrl = new Uri($"{_callbackScheme}://oauth-complete");

        try
        {
            // SECURITY: the completion page refuses a code that does not belong to an attempt started
            // on this device (a deep link carrying someone else's code would otherwise sign the app in
            // as them), so the brokered flow starts one too and round-trips its value.
            //
            // SECURITY: another app can register the same custom scheme and receive the completion
            // redirect, code included. A per-attempt proof-key verifier stays on this device (kept with
            // the flow state) and only its S256 challenge goes out, so the server redeems the code only
            // for the holder of the verifier: the completion page presents it at the exchange.
            var codeVerifier = CreateCodeVerifier();
            var flowState = await _flowState.BeginWithCodeVerifierAsync(codeVerifier, cancellationToken).ConfigureAwait(false);
            var stateQuery = string.IsNullOrEmpty(flowState)
                ? string.Empty
                : $"&state={Uri.EscapeDataString(flowState)}";
            var challengeQuery = $"&code_challenge={CreateCodeChallenge(codeVerifier)}&code_challenge_method=S256";
            var authorizeUrl = new Uri(
                $"{apiBase}/auth/oauth/{Uri.EscapeDataString(provider)}?returnUrl={Uri.EscapeDataString(callbackUrl.OriginalString)}{stateQuery}{challengeQuery}");

            var result = await WebAuthenticator.Default.AuthenticateAsync(
                new WebAuthenticatorOptions
                {
                    Url = authorizeUrl,
                    CallbackUrl = callbackUrl,
                },
                cancellationToken).ConfigureAwait(false);

            return CompleteSignIn(provider, result, started);
        }
        catch (TaskCanceledException)
        {
            // The user dismissed the system browser, a newer attempt replaced this one, or the
            // platform's launch activity resumed with no callback. The elapsed time tells a sheet
            // the user closed from one that never appeared.
            var exit = cancellationToken.IsCancellationRequested ? "CancelledByCaller" : "CancelledWithoutCallback";
            return Exit(provider, exit, started, ExternalSignInResult.Failed());
        }
        catch (FeatureNotSupportedException)
        {
            return Exit(provider, "NotSupported", started, ExternalSignInResult.Failed());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Any other failure (the flow-state store, a redirect the platform could not complete)
            // is a failed sign-in, not a fault: the only caller is the Login click handler, which
            // shows the generic retry message for Failed() and has no catch of its own. The exit
            // carries the exception's type name only: its message can quote the callback URI,
            // code included.
            return Exit(provider, ex.GetType().Name, started, ExternalSignInResult.Failed());
        }
    }

    private ExternalSignInResult CompleteSignIn(string provider, WebAuthenticatorResult? result, long started)
    {
        if (result?.Properties is null)
        {
            return Exit(provider, "CallbackWithoutResult", started, ExternalSignInResult.Failed());
        }

        if (!result.Properties.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
        {
            var serverError = ServerErrorCode(result);
            return Exit(provider, serverError is null ? "CallbackWithoutCode" : $"ServerError:{serverError}", started, ExternalSignInResult.Failed(serverError));
        }

        result.Properties.TryGetValue("state", out var returnedState);

        // The shared completion page owns the exchange + token storage + auth-state refresh.
        // Reusing it keeps the single-use-code contract in exactly one place.
        var returnedStateQuery = string.IsNullOrEmpty(returnedState)
            ? string.Empty
            : $"&state={Uri.EscapeDataString(returnedState)}";
        _navigationManager.NavigateTo(
            $"/auth/oauth-complete?code={Uri.EscapeDataString(code)}{returnedStateQuery}");
        return Exit(provider, "CodeReceived", started, ExternalSignInResult.Success);
    }

    /// <summary>
    /// A completion the server could not finish comes back as <c>error=&lt;code&gt;</c>. The server's
    /// code is a fixed name and safe to log; anything else in that parameter is dropped, because a
    /// custom-scheme callback can be sent by another app. The same shape check makes it safe to hand
    /// to the Login page, which maps it to words (an unknown code reads as the generic refusal) and
    /// never shows it raw.
    /// </summary>
    /// <returns>The server's error code, or <see langword="null"/> when the callback carried none it recognizes.</returns>
    private static string? ServerErrorCode(WebAuthenticatorResult result) =>
        result.Properties.TryGetValue("error", out var error)
            && error is { Length: > 0 and <= 80 }
            && error.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
                ? error
                : null;

    /// <summary>A fresh RFC 7636 verifier: 32 random bytes, base64url without padding (43 characters).</summary>
    private static string CreateCodeVerifier() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>The S256 challenge of <paramref name="codeVerifier"/>: base64url of its SHA-256, without padding.</summary>
    private static string CreateCodeChallenge(string codeVerifier) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

    private ExternalSignInResult Exit(string provider, string exit, long started, ExternalSignInResult result)
    {
        var elapsedMilliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        LogExit(_logger, provider, exit, elapsedMilliseconds);
        return result;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "External sign-in started for {Provider}")]
    private static partial void LogStarted(ILogger logger, string provider);

    [LoggerMessage(Level = LogLevel.Information, Message = "External sign-in for {Provider} ended with {Exit} after {ElapsedMilliseconds} ms")]
    private static partial void LogExit(ILogger logger, string provider, string exit, long elapsedMilliseconds);
}
