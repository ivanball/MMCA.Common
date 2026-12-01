using MMCA.Common.UI.Services.Auth;

namespace MMCA.Common.UI.Services.Api;

/// <summary>
/// Builds a request to an anonymous API endpoint (sign-in, registration, password reset, email
/// confirmation, the passkey sign-in options) that the <c>"APIClient"</c> pipeline sends without a
/// bearer header. The request sets <see cref="AuthDelegatingHandler.SkipBearer"/>, exactly as the
/// token refresh POST does, so the handler neither reads the token storage (on WebAssembly and MAUI an
/// expired stored token would otherwise trigger a refresh round trip before the user has even signed
/// in) nor reports a 401 to the storage as a rejected session: a wrong password is not the end of the
/// session the device may still hold.
/// </summary>
internal static class AnonymousApiRequest
{
    /// <summary>Creates a bearer-less <c>POST</c> carrying <paramref name="body"/> as JSON.</summary>
    /// <typeparam name="TBody">The payload type.</typeparam>
    /// <param name="relativeUrl">The endpoint, relative to the API client.</param>
    /// <param name="body">The payload, serialized as JSON.</param>
    /// <returns>The request; the caller sends and disposes it.</returns>
    public static HttpRequestMessage PostJson<TBody>(string relativeUrl, TBody body) =>
        Post(relativeUrl, JsonContent.Create(body));

    /// <summary>Creates a bearer-less <c>POST</c> with the given content (none when null).</summary>
    /// <param name="relativeUrl">The endpoint, relative to the API client.</param>
    /// <param name="content">The body, or <see langword="null"/> for an empty POST.</param>
    /// <returns>The request; the caller sends and disposes it.</returns>
    public static HttpRequestMessage Post(string relativeUrl, HttpContent? content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(relativeUrl, UriKind.Relative))
        {
            Content = content,
        };
        request.Options.Set(AuthDelegatingHandler.SkipBearer, true);
        return request;
    }
}
