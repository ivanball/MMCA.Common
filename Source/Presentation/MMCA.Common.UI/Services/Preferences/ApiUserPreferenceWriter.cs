using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using MMCA.Common.Shared.Resilience;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;

namespace MMCA.Common.UI.Services.Preferences;

/// <summary>
/// Default <see cref="IUserPreferenceWriter"/>: PUTs the preference to <c>auth/preferences</c> via the
/// shared <c>"APIClient"</c> (whose handlers add Accept-Language), attaching the bearer token it read
/// itself on the request message. No-ops when there is no usable token and swallows transport errors,
/// so persistence is strictly best-effort over the cookie-based runtime channel (ADR-027 / ADR-028).
/// Hosts without that endpoint (e.g. the Helpdesk seed) simply do not register this writer.
/// <para>
/// The bearer goes on the request rather than being left to <c>AuthDelegatingHandler</c>: in Blazor
/// Server that handler resolves in a separate DI scope whose token store is empty, so relying on it
/// sends the write anonymous and earns a 401. The handler leaves an existing <c>Authorization</c>
/// header alone, so WASM and MAUI see no change. The header is set per request, never on the factory
/// client's shared default headers.
/// </para>
/// <para>
/// Best-effort means the caller never learns the write failed, which makes a doomed request pure cost:
/// it cannot help the user and it still lands in failed-request telemetry. Both guards below exist to
/// keep a signed-out or stale session from spending one 401 per theme or culture toggle, which at low
/// traffic is enough on its own to trip a failed-request alert rule.
/// </para>
/// <para>
/// A save the API turns away for now (429 or 503 with a <c>Retry-After</c>) is sent once more after the
/// wait the server asked for. That happens in the background, because the caller may be about to reload
/// the page. The retry lives in this process: a full page load in a WebAssembly head ends it.
/// </para>
/// </summary>
/// <param name="httpClientFactory">Factory for the named <c>"APIClient"</c>.</param>
/// <param name="tokenStorageService">Supplies the token this writer decides against.</param>
/// <param name="timeProvider">The clock token freshness is measured on; <see cref="TimeProvider.System"/> when null.</param>
public sealed class ApiUserPreferenceWriter(
    IHttpClientFactory httpClientFactory,
    ITokenStorageService tokenStorageService,
    TimeProvider? timeProvider = null) : IUserPreferenceWriter
{
    private readonly Lock _gate = new();

    private sealed record UserPreferencesRequest(string? Culture, string? Theme);

    /// <summary>
    /// The token the API last rejected. Held for the lifetime of this scoped writer so a session the
    /// server has stopped accepting costs ONE failed request rather than one per toggle. Comparing the
    /// token itself rather than setting a latch means a fresh sign-in (a different token) resumes
    /// writing with no reset step and no staleness of its own.
    /// </summary>
    private string? _rejectedToken;

    /// <summary>The newest culture and theme asked for, so a retry never puts an older choice back.</summary>
    private string? _latestCulture;
    private string? _latestTheme;

    /// <summary>The newest save, which the next one waits on before it sends.</summary>
    private Task _lastSave = Task.CompletedTask;

    /// <summary>
    /// How long a save waits for the one before it. Bounded so a hung earlier request delays a later
    /// save (and the culture switch's reload behind it) by a few seconds at most, never indefinitely.
    /// </summary>
    internal TimeSpan PreviousSaveWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <inheritdoc/>
    /// <remarks>
    /// Saves are sent one at a time, in call order. A theme toggle followed quickly by a language
    /// switch otherwise sent two concurrent PUTs, and the switcher force-reloads as soon as its own
    /// save returns: the reload cut off the theme PUT still in flight (WASM), or the two raced on the
    /// user row's concurrency token, so the server kept the old theme and the next sign-in applied it.
    /// Serializing here makes the switcher's existing await also drain the earlier save.
    /// </remarks>
    public Task SaveAsync(string? culture, string? theme, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _latestCulture = culture ?? _latestCulture;
            _latestTheme = theme ?? _latestTheme;

            var save = SaveAfterAsync(_lastSave, culture, theme, cancellationToken);
            _lastSave = save;
            return save;
        }
    }

    private async Task SaveAfterAsync(Task previous, string? culture, string? theme, CancellationToken cancellationToken)
    {
        await WaitForAsync(previous, cancellationToken);

        var token = await tokenStorageService.GetAccessTokenAsync();
        if (await PutAsync(token, culture, theme, cancellationToken) is { } wait)
        {
            // Not awaited: the culture switch reloads the page as soon as this save returns, and a rate
            // limit window can be a minute long.
            _ = RetryOnceAsync(wait, token, culture, theme, cancellationToken);
        }
    }

    // Best-effort either way: a fault, a timeout or a cancellation of the earlier save only ends the
    // wait, and the next save goes ahead.
    private ConfiguredTaskAwaitable WaitForAsync(Task previous, CancellationToken cancellationToken) =>
        previous.WaitAsync(PreviousSaveWait, timeProvider ?? TimeProvider.System, cancellationToken)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);

    /// <summary>
    /// Sends a refused save once more after <paramref name="wait"/>, minus whatever a newer save has
    /// replaced since. It keeps the bearer of the first attempt: the storage may belong to a scope that
    /// has ended by then, and another user may have signed in on this device.
    /// </summary>
    private async Task RetryOnceAsync(TimeSpan wait, string? token, string? culture, string? theme, CancellationToken cancellationToken)
    {
        await Task.Delay(wait, timeProvider ?? TimeProvider.System, cancellationToken)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        lock (_gate)
        {
            var currentCulture = string.Equals(culture, _latestCulture, StringComparison.Ordinal) ? culture : null;
            var currentTheme = string.Equals(theme, _latestTheme, StringComparison.Ordinal) ? theme : null;
            if (currentCulture is null && currentTheme is null)
            {
                return;
            }

            _lastSave = ResendAsync(_lastSave);

            async Task ResendAsync(Task previous)
            {
                await WaitForAsync(previous, cancellationToken);
                await PutAsync(token, currentCulture, currentTheme, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Sends one save. Returns the wait the API asked for when it turned the save away for now, and
    /// <see langword="null"/> in every other case, where sending it again would not help.
    /// </summary>
    private async Task<TimeSpan?> PutAsync(string? token, string? culture, string? theme, CancellationToken cancellationToken)
    {
        // Anonymous users have no profile to persist to, and an expired token cannot acquire one: the
        // cookie is the only channel either way. IsFresh covers null and unreadable tokens too, so this
        // is also the anonymous guard.
        if (!JwtTokenInfo.IsFresh(token, JwtTokenInfo.DefaultExpirySkew, timeProvider ?? TimeProvider.System))
        {
            return null;
        }

        // Still current and already refused once. A token can be unexpired and rejected anyway (revoked
        // session, rotated signing key, a user the API now treats as gone), so expiry alone is not
        // enough to predict this.
        if (string.Equals(token, _rejectedToken, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var client = httpClientFactory.CreateClient("APIClient");
            using var request = new HttpRequestMessage(HttpMethod.Put, new Uri("auth/preferences", UriKind.Relative))
            {
                Content = JsonContent.Create(new UserPreferencesRequest(culture, theme)),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // As CreateAuthenticatedClientAsync does: the handler's own storage is another instance, so
            // it is told which one this bearer came from, and a 401 renews (or ends) THIS session.
            AuthDelegatingHandler.TrackTokenOwner(token!, tokenStorageService);
            using var response = await client.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                _rejectedToken = token;
            }

            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                && RetryAfterHeader.TryGetDelay(response, timeProvider ?? TimeProvider.System, out var wait))
            {
                return wait;
            }
        }
        catch (HttpRequestException)
        {
            // Best-effort: the cookie/localStorage already hold the choice for this device.
        }
        catch (TaskCanceledException)
        {
            // Navigation/timeout cancelled the persist; the cookie is still set.
        }

        return null;
    }
}
