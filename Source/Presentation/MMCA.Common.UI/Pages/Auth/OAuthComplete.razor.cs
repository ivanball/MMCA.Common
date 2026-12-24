using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Common;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.TwoFactor;
using MudBlazor;

namespace MMCA.Common.UI.Pages.Auth;

/// <summary>
/// Code-behind for <c>/auth/oauth-complete</c>, where an external sign-in lands. The completion
/// endpoint mints a single-use code and carries it here in the URL; the tokens are exchanged
/// out-of-band (POST <c>auth/oauth/exchange</c>), so they never appear in the address bar, browser
/// history, the Referer header, or server logs.
/// <para>
/// When the exchange answers that the account has a second factor, the page asks for the code with the
/// sign-in page's step and sends it with the same completion code and proof-key verifier. Neither the
/// step nor the typed code reaches the address.
/// </para>
/// </summary>
public partial class OAuthComplete
{
    // The error code of the exchange's "Invalid sign-in code" answer as the client reads it: the code is
    // unknown, spent, or out of time or tries.
    private const string EndedAttemptCode = "Http.400";

    private readonly SecondFactorCode _codeModel = new();
    private MudTextField<string>? _codeField;
    private string? _error;

    // The query this page last acted on. A native head re-delivers a completion deep link to the page
    // already showing: the router keeps this component and only the query parameters change, so the
    // page processes each new query once. It still runs after render, never in OnParametersSetAsync,
    // because the flow-state store needs JS interop that a prerender does not have.
    private string? _processedQuery;

    // The completion code and its verifier, kept for the second call: completing the attempt forgot
    // the verifier, and the query may already name another attempt by then.
    private string _completionCode = string.Empty;
    private string? _codeVerifier;

    // Set once a completion succeeded and the page is leaving: the query change that navigation raises
    // is not a new completion URL.
    private bool _completed;

    // The exchange answered that the account needs its second factor: the code step is shown.
    private bool _awaitingSecondFactor;
    private bool _focusCode;
    private bool _isVerifying;

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        var query = string.Join('\n', Error, Code, State, ReturnUrl);
        if (!_completed && query != _processedQuery)
        {
            _processedQuery = query;
            LeaveCodeStep();
            _error = null;

            // A new completion URL replaces whatever the last one left on the page.
            StateHasChanged();
            await CompleteAsync();
            StateHasChanged();
            return;
        }

        if (_focusCode && _codeField is not null)
        {
            _focusCode = false;
            await _codeField.FocusAsync();
        }
    }

    /// <summary>Processes a completion URL: refuses it, or exchanges its code.</summary>
    private async Task CompleteAsync()
    {
        if (!string.IsNullOrEmpty(Error))
        {
            _error = L["Auth.OAuth.Failed", Error];
            return;
        }

        if (string.IsNullOrEmpty(Code))
        {
            _error = L["Auth.OAuth.MissingCode"];
            return;
        }

        // Read before the attempt is consumed: a native head started the attempt with a proof-key
        // verifier, and the exchange must present it (a web attempt has none and sends none).
        _completionCode = Code;
        _codeVerifier = await OAuthFlowState.FindCodeVerifierAsync(State);

        if (!await OAuthFlowState.TryCompleteAsync(State))
        {
            // No attempt was started on this client, it expired, or the value came back different:
            // exchanging would sign this app in as whoever the code was minted for.
            _error = L["Auth.OAuth.UnexpectedCompletion"];
            return;
        }

        await ExchangeAsync(twoFactorCode: null);
    }

    /// <summary>Sends the typed second-factor code with the completion code the page kept.</summary>
    private async Task SubmitCodeAsync()
    {
        if (_isVerifying || !_awaitingSecondFactor)
        {
            return;
        }

        _error = null;
        if (string.IsNullOrWhiteSpace(_codeModel.Code))
        {
            _error = L["Auth.Login.SecondFactor.CodeRequired"];
            _focusCode = true;
            return;
        }

        _isVerifying = true;
        try
        {
            await ExchangeAsync(_codeModel.Code.Trim());
        }
        finally
        {
            _isVerifying = false;
        }
    }

    /// <summary>
    /// Takes the step a refused exchange asks for: the code step for an account with a second factor
    /// (kept, with the message, while the attempt still waits on the server), otherwise the failure and
    /// the way back to sign-in.
    /// </summary>
    private void ShowRefusal(Result result)
    {
        var refusal = LoginRefusals.Classify(result);
        if (refusal is LoginRefusal.SecondFactorRequired or LoginRefusal.SecondFactorInvalid)
        {
            AskForCode(refusal == LoginRefusal.SecondFactorRequired
                ? null
                : LoginRefusals.Describe(result, L, "Auth.OAuth.CompleteFailed"));
        }
        else if (_awaitingSecondFactor && IsStillWaiting(result))
        {
            _error = ErrorTypeSeverity.MostSevere(result.Errors).Type == ErrorType.TooManyRequests
                ? LoginRefusals.Describe(result, L, "Auth.Login.GenericError")
                : L["Auth.Login.GenericError"];
        }
        else
        {
            LeaveCodeStep();
            _error = EndedMessage(result);
        }
    }

    /// <summary>The page's one heading: what the user is asked to do, or what the page is doing.</summary>
    private string HeadingText()
    {
        if (_awaitingSecondFactor)
        {
            return L["Auth.TwoFactor.Title"];
        }

        return string.IsNullOrEmpty(_error) ? L["Auth.OAuth.CompletingSignIn"] : L["Auth.Login.PageTitle"];
    }

    private void AskForCode(string? error)
    {
        _awaitingSecondFactor = true;
        _codeModel.Code = null;
        _focusCode = true;
        _error = error;
    }

    private void LeaveCodeStep()
    {
        _awaitingSecondFactor = false;
        _codeModel.Code = null;
        _focusCode = false;
    }

    /// <summary>
    /// Whether the attempt still waits on the server after this refusal: a lockout or a throttled call,
    /// and a call that failed (no connection, a timeout, a server fault). A sign-in the server completed
    /// but this device could not keep has spent it.
    /// </summary>
    private static bool IsStillWaiting(Result result) =>
        ErrorTypeSeverity.MostSevere(result.Errors).Type is ErrorType.TooManyRequests or ErrorType.Unexpected or ErrorType.Unavailable
        && !LoginRefusals.HasCode(result, AuthUIService.TokenStorageUnavailableCode)
        && !LoginRefusals.HasCode(result, AuthUIService.MissingAccessTokenCode);

    private string EndedMessage(Result result) =>
        LoginRefusals.HasCode(result, EndedAttemptCode)
            ? L["Auth.OAuth.AttemptEnded"]
            : result.LocalizedErrorMessage(L) ?? L["Auth.OAuth.CompleteFailed"].Value;

    /// <summary>EditForm model of the code step; the page checks the code itself, as the sign-in page does.</summary>
    private sealed class SecondFactorCode
    {
        /// <summary>Gets or sets the code from the authenticator app, or a recovery code.</summary>
        public string? Code { get; set; }
    }
}
