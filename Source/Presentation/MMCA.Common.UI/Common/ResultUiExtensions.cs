using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Resources;
using Microsoft.Extensions.Localization;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Resources;
using MMCA.Common.UI.Services.Api;

namespace MMCA.Common.UI.Common;

/// <summary>
/// The page-side half of the Result transport (ADR-013): the four things a Blazor page ever does
/// with a failed <see cref="Result"/>, written once so no page hand-rolls them again.
/// <list type="bullet">
///   <item><see cref="Result{T}.TryGetValue(out T)"/> (on the result itself): unwrap the value, or fall through to the error branch.</item>
///   <item><see cref="OnFailureSetError{T}(Result{T}, Action{string}, IStringLocalizer)"/>: push the message into a page field rendered by an inline alert.</item>
///   <item><see cref="NotifyOnFailure{T}(Result{T}, IToastService, IStringLocalizer, ToastSeverity, string)"/>: raise the message as a toast (with a fallback that hides an unexpected fault's diagnostic text).</item>
///   <item><see cref="HasErrorType"/> and friends: branch on WHY it failed (a 401 redirect, a 404 empty state).</item>
/// </list>
/// <para>
/// <b>Localization.</b> Every message is looked up as a resource key with pass-through: a message
/// that matches a key in the supplied <see cref="IStringLocalizer"/> renders translated, and one
/// that does not renders verbatim. That is what lets the same call site handle both an API error
/// whose text the server already localized and a client-side error whose <c>Message</c> is a
/// resource key (ADR-027). The failures the client synthesized itself, with no server-phrased
/// message to pass through (a bodiless HTTP status, a transport failure, a client timeout, a 2xx
/// body that could not be read), are looked up by their error CODE instead (<c>Http.{status}</c>,
/// then the generic <c>Http.Status</c> format, <c>Http.TransportFailure</c>, <c>Http.Timeout</c>,
/// <c>Http.MalformedResponse</c>, <c>Http.FileTooLarge</c>). A code the
/// supplied localizer does not hold resolves from the framework's own <c>SharedResource</c> pair for
/// the current UI culture, so a page that passes its own <c>IStringLocalizer&lt;PageType&gt;</c>
/// still shows the translated sentence; the English message is the last resort.
/// </para>
/// <para>
/// <b>Deduplication and order.</b> Messages are made distinct (ordinal) and ordered most severe
/// first via <see cref="ErrorTypeSeverity"/>, so a real 403 or 500 leads and an incidental
/// validation message never buries it. A failure that carries the same message under several codes
/// (a common shape once <c>Result.Combine</c> aggregates invariants) reads as one sentence.
/// </para>
/// </summary>
/// <example>
/// Before (exception-based):
/// <code>
/// try
/// {
///     var dto = await Service.GetByIdAsync(id, cancellationToken: _cts.LifetimeToken());
///     if (dto is null)
///     {
///         _errorMessage = L["Entity.NotFound"];
///         return;
///     }
///
///     _model = dto;
/// }
/// catch (Exception ex)
/// {
///     Toast.Error(ErrorMessages.LoadError(Title, ex));
/// }
/// </code>
/// After (Result-based):
/// <code>
/// var result = await Service.GetByIdAsync(id, cancellationToken: _cts.LifetimeToken());
/// if (result.TryGetValue(out var dto))
/// {
///     _model = dto;
/// }
/// else
/// {
///     result.NotifyOnFailure(Toast, L);
/// }
/// </code>
/// </example>
public static partial class ResultUiExtensions
{
    // Format resource ({0} = the status code) for a synthesized HTTP failure whose status has no
    // Http.{status} resource of its own.
    private const string HttpStatusFallbackKey = "Http.Status";

    // The framework's own SharedResource pair (Resources/SharedResource.resx and its culture
    // siblings), read directly rather than through DI so every call site gets the fallback without
    // passing a second localizer. A consumer page localizes through its own resource pair, which
    // holds no Http.* keys, so the synthesized failures resolve their translation here.
    private static readonly ResourceManager SharedResources = new(typeof(SharedResource));

    /// <summary>
    /// <see cref="Result{T}.TryGetValue(out T)"/> with the errors handed back on the failing
    /// branch, for a page that wants to inspect them rather than only render them.
    /// <para>
    /// One edge is worth knowing: a <em>success</em> that carries a null value also takes the
    /// failing branch, and a success has no errors, so <paramref name="errors"/> comes back empty.
    /// The framework's own services never produce that shape (a 2xx with no value fails with
    /// <c>Http.EmptyResponse</c>), and the renderers here treat an empty list as nothing to say
    /// rather than an empty alert, but a caller that switches on the error list should not assume
    /// it is non-empty.
    /// </para>
    /// </summary>
    /// <typeparam name="T">The success value type.</typeparam>
    /// <param name="result">The result to unwrap.</param>
    /// <param name="value">The success value when this returns <see langword="true"/>.</param>
    /// <param name="errors">The errors when this returns <see langword="false"/>; empty otherwise.</param>
    /// <returns><see langword="true"/> when the result succeeded and carries a non-null value.</returns>
    public static bool TryGetValue<T>(
        this Result<T> result,
        [NotNullWhen(true)] out T? value,
        out IReadOnlyList<Error> errors)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.IsSuccess && result.Value is not null)
        {
            value = result.Value;
            errors = [];
            return true;
        }

        value = default;
        errors = result.Errors;
        return false;
    }

    /// <summary>
    /// The failure's distinct localized messages, most severe first. Empty for a success, so a
    /// caller can bind it straight to a list without a null or success check.
    /// </summary>
    /// <param name="result">The result to read.</param>
    /// <param name="localizer">
    /// Resolves each message as a resource key, passing unknown keys through verbatim.
    /// <see langword="null"/> leaves every message verbatim.
    /// </param>
    /// <returns>The distinct localized messages.</returns>
    public static IReadOnlyList<string> LocalizedErrorMessages(this Result result, IStringLocalizer? localizer = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.IsSuccess)
        {
            return [];
        }

        return [.. result.Errors
            .OrderByDescending(error => ErrorTypeSeverity.Rank(error.Type))
            .Select(error => LocalizeError(error, localizer))
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The whole failure as one sentence: <see cref="LocalizedErrorMessages"/> joined by a space,
    /// which is the single string an inline alert or a snackbar shows.
    /// <see langword="null"/> for a success.
    /// </summary>
    /// <param name="result">The result to read.</param>
    /// <param name="localizer">Resolves each message as a resource key, passing unknown keys through.</param>
    /// <returns>The composed message, or <see langword="null"/> when the result succeeded.</returns>
    public static string? LocalizedErrorMessage(this Result result, IStringLocalizer? localizer = null)
    {
        var messages = result.LocalizedErrorMessages(localizer);
        return messages.Count == 0 ? null : string.Join(" ", messages);
    }

    /// <summary>
    /// Localizes and deduplicates a plain message list: the <c>MudForm.Errors</c> shape, whose
    /// entries are resource keys produced by the model's DataAnnotations.
    /// </summary>
    /// <param name="messages">The raw messages. <see langword="null"/> yields an empty list.</param>
    /// <param name="localizer">Resolves each message as a resource key, passing unknown keys through.</param>
    /// <returns>The distinct localized messages, in their original order.</returns>
    /// <example>
    /// Replaces the hand-rolled <c>_form.Errors.Select(e =&gt; L[e].Value).Distinct(StringComparer.Ordinal)</c>.
    /// </example>
    public static IReadOnlyList<string> LocalizeDistinct(IEnumerable<string>? messages, IStringLocalizer? localizer = null)
    {
        if (messages is null)
        {
            return [];
        }

        return [.. messages
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Select(message => Localize(message, localizer))
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Hands the composed failure message to the page's own error field (the one an inline
    /// <c>MudAlert</c> or <see cref="MMCA.Common.UI.Components.PageState.PageErrorState"/> renders), and
    /// clears it on success. Returns the same result so the call can sit inline.
    /// </summary>
    /// <param name="result">The result to inspect.</param>
    /// <param name="setError">
    /// Receives the composed message on failure and <see langword="null"/> on success. Typically
    /// <c>message =&gt; _errorMessage = message</c>.
    /// </param>
    /// <param name="localizer">Resolves each message as a resource key, passing unknown keys through.</param>
    /// <returns>The same <paramref name="result"/> instance.</returns>
    /// <example>
    /// Before:
    /// <code>
    /// var response = await AuthService.LoginAsync(request);
    /// if (response is null)
    /// {
    ///     _errorMessage = AuthService.LastError ?? L["Auth.Login.InvalidCredentials"];
    /// }
    /// </code>
    /// After:
    /// <code>
    /// var result = await AuthService.LoginAsync(request);
    /// result.OnFailureSetError(message =&gt; _errorMessage = message, L);
    /// </code>
    /// </example>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "Grandfathered public overload released after the v1.152 baseline while RS0026/RS0027 were off; changing its signature is a breaking change (RS0026/RS0027 baseline)")]
    public static Result OnFailureSetError(this Result result, Action<string?> setError, IStringLocalizer? localizer = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(setError);

        setError(result.LocalizedErrorMessage(localizer));
        return result;
    }

    /// <inheritdoc cref="OnFailureSetError(Result, Action{string}, IStringLocalizer)"/>
    /// <typeparam name="T">The success value type.</typeparam>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "Grandfathered public overload released after the v1.152 baseline while RS0026/RS0027 were off; changing its signature is a breaking change (RS0026/RS0027 baseline)")]
    public static Result<T> OnFailureSetError<T>(this Result<T> result, Action<string?> setError, IStringLocalizer? localizer = null)
    {
        OnFailureSetError((Result)result, setError, localizer);
        return result;
    }

    /// <summary>
    /// Raises the composed failure message as one toast (never one per error), and does nothing
    /// on success. Returns the same result so the call can sit inline.
    /// </summary>
    /// <param name="result">The result to inspect.</param>
    /// <param name="toast">The toast service (see <see cref="IToastService"/>).</param>
    /// <param name="localizer">Resolves each message as a resource key, passing unknown keys through.</param>
    /// <param name="severity">Toast severity; defaults to <see cref="ToastSeverity.Error"/>.</param>
    /// <param name="fallback">
    /// The page's own localized wording for the failed action. When supplied, an
    /// <see cref="ErrorType.Unexpected"/> failure shows it instead of its diagnostic text, while a
    /// refusal the API stated still shows the API's own localized message
    /// (<see cref="ActionErrorMessage"/>). <see langword="null"/> (the default) always shows the
    /// composed message.
    /// </param>
    /// <returns>The same <paramref name="result"/> instance.</returns>
    /// <example>
    /// Before:
    /// <code>
    /// catch (Exception ex)
    /// {
    ///     Toast.Error(ErrorMessages.SaveError(L["Entity.Notification"], ex));
    /// }
    /// </code>
    /// After:
    /// <code>
    /// (await Service.AddAsync(dto, _cts.LifetimeToken())).NotifyOnFailure(Toast, L);
    /// </code>
    /// A user action whose unexpected fault keeps the page's own wording:
    /// <code>
    /// (await Service.UpdateAsync(dto, LifetimeToken)).NotifyOnFailure(Toast, L, fallback: L["Snackbar.ItemSaveFailed"].Value);
    /// </code>
    /// </example>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "Grandfathered public overload released after the v1.152 baseline while RS0026/RS0027 were off; changing its signature is a breaking change (RS0026/RS0027 baseline)")]
    public static Result NotifyOnFailure(
        this Result result,
        IToastService toast,
        IStringLocalizer? localizer = null,
        ToastSeverity severity = ToastSeverity.Error,
        string? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(toast);

        var message = fallback is null
            ? result.LocalizedErrorMessage(localizer)
            : result.ActionErrorMessage(localizer, fallback);
        if (message is not null)
        {
            toast.Show(message, severity);
        }

        return result;
    }

    /// <inheritdoc cref="NotifyOnFailure(Result, IToastService, IStringLocalizer, ToastSeverity, string)"/>
    /// <typeparam name="T">The success value type.</typeparam>
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "Grandfathered public overload released after the v1.152 baseline while RS0026/RS0027 were off; changing its signature is a breaking change (RS0026/RS0027 baseline)")]
    public static Result<T> NotifyOnFailure<T>(
        this Result<T> result,
        IToastService toast,
        IStringLocalizer? localizer = null,
        ToastSeverity severity = ToastSeverity.Error,
        string? fallback = null)
    {
        NotifyOnFailure((Result)result, toast, localizer, severity, fallback);
        return result;
    }

    /// <summary>
    /// The message a failed user action shows: <paramref name="fallback"/> when the failure carries
    /// an <see cref="ErrorType.Unexpected"/> error (a 500, a transport failure, a timeout), whose own
    /// text is diagnostic rather than something to show a user, otherwise the API's stated refusal as
    /// <see cref="LocalizedErrorMessage"/> composes it, and <paramref name="fallback"/> again when that
    /// composes to nothing. <see langword="null"/> for a success.
    /// </summary>
    /// <param name="result">The result to read.</param>
    /// <param name="localizer">Resolves each message as a resource key, passing unknown keys through.</param>
    /// <param name="fallback">The page's own localized wording for the failed action.</param>
    /// <returns>The message to show, or <see langword="null"/> when the result succeeded.</returns>
    /// <example>
    /// Replaces the hand-rolled
    /// <c>result.HasErrorType(ErrorType.Unexpected) ? fallback : result.LocalizedErrorMessage(L) ?? fallback</c>.
    /// </example>
    public static string? ActionErrorMessage(this Result result, IStringLocalizer? localizer, string fallback)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallback);

        if (result.IsSuccess)
        {
            return null;
        }

        return result.HasErrorType(ErrorType.Unexpected)
            ? fallback
            : result.LocalizedErrorMessage(localizer) ?? fallback;
    }

    /// <summary>
    /// Whether the failure carries at least one error of this category. The category survives the
    /// HTTP round trip (<c>ProblemDetailsResultReader</c>), so a page can branch on the same
    /// <see cref="ErrorType"/> the server produced.
    /// </summary>
    /// <param name="result">The result to inspect.</param>
    /// <param name="errorType">The category to look for.</param>
    /// <returns><see langword="true"/> when at least one error has that category.</returns>
    public static bool HasErrorType(this Result result, ErrorType errorType)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.IsFailure && result.Errors.Any(error => error.Type == errorType);
    }

    /// <summary>
    /// Whether the target did not exist (HTTP 404), the signal a detail page turns into its
    /// "not found" state rather than an error alert.
    /// </summary>
    /// <param name="result">The result to inspect.</param>
    /// <returns><see langword="true"/> when the failure is a not-found.</returns>
    public static bool IsNotFound(this Result result) => result.HasErrorType(ErrorType.NotFound);

    /// <summary>
    /// Whether the caller is not (or no longer) authenticated (HTTP 401), the signal a page turns
    /// into a redirect to the login route rather than an error alert.
    /// </summary>
    /// <param name="result">The result to inspect.</param>
    /// <returns><see langword="true"/> when the failure is an authentication failure.</returns>
    public static bool IsUnauthorized(this Result result) => result.HasErrorType(ErrorType.Unauthorized);

    private static string LocalizeError(Error error, IStringLocalizer? localizer)
    {
        if (localizer is null)
        {
            return error.Message;
        }

        // The more specific key wins whichever resource pair holds it: the status's own
        // Http.{status} sentence, from the caller and then the shared pair, before the generic
        // Http.Status format, from the caller and then the shared pair.
        if (ProblemDetailsResultReader.TryGetSynthesizedStatus(error, out var statusCode))
        {
            return LookUpByCode(error.Code, localizer)
                ?? FormatByCode(HttpStatusFallbackKey, localizer, statusCode)
                ?? error.Message;
        }

        if (IsSynthesizedClientFailure(error))
        {
            return LookUpByCode(error.Code, localizer) ?? error.Message;
        }

        return Localize(error.Message, localizer);
    }

    // A synthesized failure's code resolved through the caller's localizer, then through the
    // framework's own SharedResource pair; null when neither holds the key.
    private static string? LookUpByCode(string code, IStringLocalizer localizer)
    {
        var fromCaller = localizer[code];
        return fromCaller.ResourceNotFound
            ? SharedResources.GetString(code, CultureInfo.CurrentUICulture)
            : fromCaller.Value;
    }

    // As LookUpByCode, for a format resource whose single argument is the HTTP status code.
    private static string? FormatByCode(string code, IStringLocalizer localizer, int statusCode)
    {
        var fromCaller = localizer[code, statusCode];
        if (!fromCaller.ResourceNotFound)
        {
            return fromCaller.Value;
        }

        var format = SharedResources.GetString(code, CultureInfo.CurrentUICulture);
        return format is null ? null : string.Format(CultureInfo.CurrentCulture, format, statusCode);
    }

    // Only the executor's own English sentence is replaced: a caller that reused one of these codes
    // with a message of its own keeps that message. A malformed 2xx body is replaced whatever its
    // message, because the reader puts the raw serializer text there (diagnostic detail, neither
    // localizable nor fit to render).
    private static bool IsSynthesizedClientFailure(Error error) => error.Code switch
    {
        HttpResultExecutor.TransportErrorCode => string.Equals(error.Message, HttpResultExecutor.TransportMessage, StringComparison.Ordinal),
        HttpResultExecutor.TimeoutErrorCode => string.Equals(error.Message, HttpResultExecutor.TimeoutMessage, StringComparison.Ordinal),
        ApiFileFetcher.TooLargeErrorCode => string.Equals(error.Message, ApiFileFetcher.TooLargeMessage, StringComparison.Ordinal),
        ProblemDetailsResultReader.MalformedResponseCode => true,
        _ => false,
    };

    private static string Localize(string message, IStringLocalizer? localizer)
    {
        if (localizer is null || string.IsNullOrWhiteSpace(message))
        {
            return message;
        }

        var localized = localizer[message];
        return localized.ResourceNotFound ? message : localized.Value;
    }
}
