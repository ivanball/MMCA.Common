using System.Buffers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using MMCA.Common.UI.Web.SameOriginProxy;

namespace MMCA.Common.UI.Web.ApiPassThrough;

/// <summary>
/// Lets single, named requests from outside through the website to an API that has no public address of its
/// own: the notice a payment provider sends, and the return of a visitor from an outside sign-in. They go
/// over the connection of the same-origin API proxy, and work whether or not
/// <see cref="SameOriginApiProxySettings.ForwardApiRequests"/> is on.
/// </summary>
/// <remarks>
/// Both are anonymous (the API decides who the caller is), carry no antiforgery requirement (the caller is
/// not a page of this website) and stay out of the OpenAPI description. The website's own rate limiter
/// applies as it does to every other endpoint; a provider that sends many notices from few addresses may need
/// <c>.DisableRateLimiting()</c> or a policy of its own on what is returned.
/// </remarks>
public static class ApiPassThroughEndpointExtensions
{
    /// <summary>The largest provider notice that is taken when nothing else is said: 256 KB.</summary>
    public const long DefaultMaxNoticeSize = 256 * 1024;

    // Route syntax, a query or fragment, an escape and a backslash: none belongs in a literal path.
    private static readonly SearchValues<char> NotLiteral = SearchValues.Create("{}*?#%\\");

    extension(IEndpointRouteBuilder endpoints)
    {
        /// <summary>
        /// Passes a provider's notice (a payment webhook) on to the API. The body arrives there byte for
        /// byte, because the provider's signature covers exactly those bytes; of the request's headers only
        /// the content type and length and the ones named here go along, and nothing of the query string.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>The API checks the signature.</b> The website proves nothing about the caller, so the endpoint
        /// behind this must verify the provider's signature, and must expect the same notice more than once.
        /// </para>
        /// <para>
        /// An API that cannot be reached is answered 502 and one that is too slow 504, so the provider sends
        /// the notice again later; the website never sends one twice itself. A cookie the API sets does not
        /// come back.
        /// </para>
        /// </remarks>
        /// <param name="path">Where the provider sends its notices on this website, a literal path.</param>
        /// <param name="apiPath">The path of the API's endpoint, relative to the proxy's gateway address.</param>
        /// <param name="forwardedHeaders">
        /// The headers the API needs to check the notice, for example <c>Stripe-Signature</c>. Never
        /// <c>Cookie</c>, <c>Host</c> or an <c>X-Forwarded-</c> header: those are the website's to set.
        /// </param>
        /// <param name="maxRequestBodySize">The largest notice taken, in bytes; a larger one is answered 413.</param>
        /// <returns>The endpoint's convention builder.</returns>
        /// <exception cref="ArgumentException">A path is not literal, or a header may not be named.</exception>
        /// <exception cref="InvalidOperationException"><c>AddCommonSameOriginApiProxy</c> was not called.</exception>
        public IEndpointConventionBuilder MapProviderNotice(
            string path,
            string apiPath,
            IReadOnlyCollection<string> forwardedHeaders,
            long maxRequestBodySize = DefaultMaxNoticeSize)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            ArgumentNullException.ThrowIfNull(forwardedHeaders);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRequestBodySize);
            foreach (var header in forwardedHeaders)
            {
                RequireForwardable(header);
            }

            var transformer = new ProviderNoticeTransformer(RequireLiteral(apiPath, nameof(apiPath)), forwardedHeaders, TrustedCaller.Of(endpoints.ServiceProvider));
            return Map(endpoints, path, nameof(MapProviderNotice), HttpMethods.Post, transformer, maxRequestBodySize);
        }

        /// <summary>
        /// Passes a visitor's return from an outside sign-in (Google, a company directory) on to the API,
        /// which finishes the sign-in and redirects. The query and the visitor's cookies go along, because
        /// the sign-in state is in them; the website's own session cookies and an <c>Authorization</c> header
        /// do not. The redirect and the cookies the API sets come back untouched.
        /// </summary>
        /// <remarks>
        /// The API sees this website's host and scheme in <c>X-Forwarded-Host</c> and
        /// <c>X-Forwarded-Proto</c>, which it must be configured to trust, so the return address it gives the
        /// outside service is the public one. The request that STARTS the sign-in sets the state cookie, so it
        /// needs a mapping of its own.
        /// </remarks>
        /// <param name="path">The return address on this website, a literal path.</param>
        /// <param name="apiPath">The path of the API's endpoint, relative to the gateway; the same path when omitted.</param>
        /// <returns>The endpoint's convention builder.</returns>
        /// <exception cref="ArgumentException">A path is not literal.</exception>
        /// <exception cref="InvalidOperationException"><c>AddCommonSameOriginApiProxy</c> was not called.</exception>
        public IEndpointConventionBuilder MapSignInCallback(string path, string? apiPath = null)
        {
            ArgumentNullException.ThrowIfNull(endpoints);

            var transformer = new SignInCallbackTransformer(RequireLiteral(apiPath ?? path, apiPath is null ? nameof(path) : nameof(apiPath)), TrustedCaller.Of(endpoints.ServiceProvider));
            return Map(endpoints, path, nameof(MapSignInCallback), HttpMethods.Get, transformer, maxRequestBodySize: null);
        }
    }

    private static IEndpointConventionBuilder Map(
        IEndpointRouteBuilder endpoints,
        string path,
        string caller,
        string method,
        ApiPassThroughTransformer transformer,
        long? maxRequestBodySize)
    {
        RequireLiteral(path, nameof(path));

        var services = endpoints.ServiceProvider;
        if (services.GetService<SameOriginApiProxyMarker>() is null)
        {
            throw new InvalidOperationException($"{caller} requires services.AddCommonSameOriginApiProxy(configuration).");
        }

        var passThrough = ActivatorUtilities.CreateInstance<ApiPassThroughEndpoint>(services, new ApiPassThroughRoute(method, transformer, maxRequestBodySize));

        // Every method, with the wrong ones refused inside: a route for one method would leave the others to
        // whatever else matches the path, such as the page the website shows for an unknown address.
        return endpoints.Map(path, passThrough.InvokeAsync)
            .ExcludeFromDescription()
            .AllowAnonymous()
            .DisableAntiforgery();
    }

    private static string RequireLiteral(string path, string parameter)
    {
        if (string.IsNullOrWhiteSpace(path) || path[0] != '/' || path[^1] == '/' || path.Contains("//", StringComparison.Ordinal) || path.AsSpan().ContainsAny(NotLiteral) || path.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException($"'{path}' is not a literal path: it must start with '/', must not end with one, and cannot hold route syntax, a query or whitespace.", parameter);
        }

        return path;
    }

    private static void RequireForwardable(string header)
    {
        if (string.IsNullOrWhiteSpace(header)
            || string.Equals(header, HeaderNames.Cookie, StringComparison.OrdinalIgnoreCase)
            || string.Equals(header, HeaderNames.Host, StringComparison.OrdinalIgnoreCase)
            || header.StartsWith(ApiPassThroughTransformer.ForwardedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"The header '{header}' cannot be passed on from the caller.", nameof(header));
        }
    }
}
