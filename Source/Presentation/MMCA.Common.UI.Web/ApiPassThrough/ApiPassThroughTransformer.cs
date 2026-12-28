using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using MMCA.Common.Aspire.Gateway;
using MMCA.Common.UI.Web.SameOriginProxy;
using Yarp.ReverseProxy.Forwarder;

namespace MMCA.Common.UI.Web.ApiPassThrough;

/// <summary>
/// The secret that tells the gateway a request comes from this website, from the same section
/// <c>AddTrustedCallerHeader</c> reads. With it the gateway counts the visitor named in
/// <c>X-Forwarded-For</c> instead of the website.
/// </summary>
internal readonly record struct TrustedCaller(string HeaderName, string? Secret)
{
    public static TrustedCaller Of(IServiceProvider services)
    {
        var settings = services.GetService<IConfiguration>()?.GetSection(GatewayRateLimitingSettings.SectionName).Get<GatewayRateLimitingSettings>()
            ?? new GatewayRateLimitingSettings();
        return new TrustedCaller(settings.TrustedCallerHeaderName, settings.TrustedCallerSecret);
    }

    /// <summary>Replaces whatever the caller sent under that name, also when there is no secret to send.</summary>
    public void Apply(HttpRequestHeaders headers)
    {
        if (string.IsNullOrWhiteSpace(HeaderName))
        {
            return;
        }

        headers.Remove(HeaderName);
        if (!string.IsNullOrWhiteSpace(Secret))
        {
            headers.TryAddWithoutValidation(HeaderName, Secret);
        }
    }
}

/// <summary>
/// What the two pass-through requests share: the fixed path at the API, the <c>X-Forwarded-*</c> headers as
/// this website sees the caller (YARP's defaults, which replace what the caller sent), and the trusted-caller
/// header. Shared by every request of its path, so it holds no state of one.
/// </summary>
internal abstract class ApiPassThroughTransformer(string apiPath, TrustedCaller trustedCaller) : HttpTransformer
{
    internal const string ForwardedPrefix = "X-Forwarded-";

    public string ApiPath => apiPath;

    public sealed override async ValueTask TransformRequestAsync(
        HttpContext httpContext,
        HttpRequestMessage proxyRequest,
        string destinationPrefix,
        CancellationToken cancellationToken)
    {
        await Default.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken).ConfigureAwait(false);
        proxyRequest.RequestUri = RequestUtilities.MakeDestinationAddress(destinationPrefix, apiPath, QueryOf(httpContext.Request));
        Reduce(proxyRequest);
        trustedCaller.Apply(proxyRequest.Headers);
    }

    /// <summary>The query the API gets.</summary>
    protected abstract QueryString QueryOf(HttpRequest request);

    /// <summary>Takes out of the request what the API is not to see.</summary>
    protected abstract void Reduce(HttpRequestMessage request);
}

/// <summary>A provider's notice: the body, the named headers, nothing else.</summary>
internal sealed class ProviderNoticeTransformer(string apiPath, IReadOnlyCollection<string> forwardedHeaders, TrustedCaller trustedCaller)
    : ApiPassThroughTransformer(apiPath, trustedCaller)
{
    private readonly HashSet<string> _forwarded = new(forwardedHeaders, StringComparer.OrdinalIgnoreCase);

    public override async ValueTask<bool> TransformResponseAsync(
        HttpContext httpContext,
        HttpResponseMessage? proxyResponse,
        CancellationToken cancellationToken)
    {
        var copyBody = await Default.TransformResponseAsync(httpContext, proxyResponse, cancellationToken).ConfigureAwait(false);
        httpContext.Response.Headers.Remove(HeaderNames.SetCookie);
        return copyBody;
    }

    protected override QueryString QueryOf(HttpRequest request) => QueryString.Empty;

    protected override void Reduce(HttpRequestMessage request)
    {
        Keep(request.Headers, name => _forwarded.Contains(name) || name.StartsWith(ForwardedPrefix, StringComparison.OrdinalIgnoreCase));
        if (request.Content is { } content)
        {
            Keep(content.Headers, name => _forwarded.Contains(name)
                || string.Equals(name, HeaderNames.ContentType, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, HeaderNames.ContentLength, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static void Keep(HttpHeaders headers, Func<string, bool> kept)
    {
        foreach (var name in headers.NonValidated.Select(static header => header.Key).Where(name => !kept(name)).ToList())
        {
            headers.Remove(name);
        }
    }
}

/// <summary>A visitor back from an outside sign-in: everything but what proves who they are to this website.</summary>
internal sealed class SignInCallbackTransformer(string apiPath, TrustedCaller trustedCaller)
    : ApiPassThroughTransformer(apiPath, trustedCaller)
{
    protected override QueryString QueryOf(HttpRequest request) => request.QueryString;

    protected override void Reduce(HttpRequestMessage request)
    {
        request.Headers.Authorization = null;
        SameOriginProxyTransformer.RemoveSessionCookies(request.Headers);
    }

    public override ValueTask<bool> TransformResponseAsync(
        HttpContext httpContext,
        HttpResponseMessage? proxyResponse,
        CancellationToken cancellationToken) =>
        Default.TransformResponseAsync(httpContext, proxyResponse, cancellationToken);
}
