using System.Net;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.UI.Web.SameOriginProxy;
using Yarp.ReverseProxy.Forwarder;

namespace MMCA.Common.UI.Web.ApiPassThrough;

/// <summary>One mapped path: the method it takes, how it is passed on, and the largest body.</summary>
internal sealed record ApiPassThroughRoute(string Method, ApiPassThroughTransformer Transformer, long? MaxRequestBodySize);

/// <summary>The request delegate behind one path of <see cref="ApiPassThroughEndpointExtensions"/>.</summary>
internal sealed partial class ApiPassThroughEndpoint(
    ApiPassThroughRoute route,
    IHttpForwarder forwarder,
    SameOriginProxyInvoker invoker,
    IOptions<SameOriginApiProxySettings> settings,
    ILogger<ApiPassThroughEndpoint> logger)
{
    // Shorter than the proxy's: a payment provider gives up on its own after some seconds and counts that as a
    // failed notice, so an answer that comes later helps nobody.
    private static readonly ForwarderRequestConfig RequestConfig = new()
    {
        ActivityTimeout = TimeSpan.FromSeconds(20),
        Version = HttpVersion.Version11,
        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // What the API answers goes back as sent, never as this host's page for that status.
        if (context.Features.Get<IStatusCodePagesFeature>() is { } statusCodePages)
        {
            statusCodePages.Enabled = false;
        }

        if (!HttpMethods.Equals(context.Request.Method, route.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = route.Method;
            return;
        }

        if (route.MaxRequestBodySize is { } limit)
        {
            if (context.Request.ContentLength > limit)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }

            // For a body that does not say how long it is.
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            {
                bodySize.MaxRequestBodySize = limit;
            }
        }

        var error = await forwarder.SendAsync(
            context, settings.Value.GatewayAddress!, invoker.Invoker, RequestConfig, route.Transformer, context.RequestAborted).ConfigureAwait(false);
        if (error != ForwarderError.None && !context.RequestAborted.IsCancellationRequested)
        {
            LogForwardFailed(logger, route.Transformer.ApiPath, error, context.Features.Get<IForwarderErrorFeature>()?.Exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The website could not pass a request on to the API at {ApiPath}: {Error}")]
    private static partial void LogForwardFailed(ILogger logger, string apiPath, ForwarderError error, Exception? exception);
}
