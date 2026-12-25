using System.Net.Http.Headers;
using System.Text.Json;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Auth.Tokens;

namespace MMCA.Common.UI.Services.Preferences;

/// <summary>
/// Default <see cref="IUserPreferenceReader"/>: GETs <c>auth/preferences</c> via the shared
/// <c>"APIClient"</c>, attaching the bearer token it read itself on the request message. Returns empty
/// preferences for anonymous users, on any transport error and for an answer that is not preferences (a
/// captive portal's page), so login reconciliation is strictly best-effort (ADR-027 / ADR-028).
/// <para>
/// The bearer goes on the request rather than being left to <c>AuthDelegatingHandler</c>: that handler
/// resolves its storage in a separate DI scope (the scope <c>AuthenticatedServiceBase</c> documents),
/// so the read carries the token of the storage this reader was given, the one its caller signed in
/// with. The handler leaves an existing <c>Authorization</c> header alone. The
/// header is set per request, never on the factory client's shared default headers.
/// </para>
/// </summary>
/// <param name="httpClientFactory">Factory for the named <c>"APIClient"</c>.</param>
/// <param name="tokenStorageService">Supplies the token this reader decides against and attaches.</param>
/// <param name="timeProvider">The clock token freshness is measured on; <see cref="TimeProvider.System"/> when null.</param>
public sealed class ApiUserPreferenceReader(
    IHttpClientFactory httpClientFactory,
    ITokenStorageService tokenStorageService,
    TimeProvider? timeProvider = null) : IUserPreferenceReader
{
    private static readonly UserPreferences Empty = new(null, null);

    /// <inheritdoc/>
    public async Task<UserPreferences> GetAsync(CancellationToken cancellationToken = default)
    {
        var token = await tokenStorageService.GetAccessTokenAsync();

        // Same guard as the writer: an expired or unreadable token buys a guaranteed 401, and this read
        // is best-effort, so the caller cannot act on the failure either way. IsFresh also covers the
        // anonymous (null) case.
        if (!JwtTokenInfo.IsFresh(token, JwtTokenInfo.DefaultExpirySkew, timeProvider ?? TimeProvider.System))
        {
            return Empty;
        }

        try
        {
            var client = httpClientFactory.CreateClient("APIClient");
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("auth/preferences", UriKind.Relative));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // As CreateAuthenticatedClientAsync does: the handler's own storage is another instance, so
            // it is told which one this bearer came from, and a 401 renews (or ends) THIS session.
            AuthDelegatingHandler.TrackTokenOwner(token!, tokenStorageService);
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return Empty;
            }

            var preferences = await response.Content.ReadFromJsonAsync<UserPreferences>(cancellationToken);
            return preferences ?? Empty;
        }
        catch (HttpRequestException)
        {
            return Empty;
        }
        catch (TaskCanceledException)
        {
            return Empty;
        }
        catch (JsonException)
        {
            return Empty;
        }
    }
}
