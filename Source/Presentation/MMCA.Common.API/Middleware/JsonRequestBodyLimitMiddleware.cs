using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace MMCA.Common.API.Middleware;

/// <summary>
/// Bounds the body of a JSON request to <c>Api:MaxJsonBodyBytes</c> (default 1 MiB) on every
/// endpoint that states no size of its own. A request whose content type is JSON
/// (<c>application/json</c>, <c>text/json</c> or <c>application/*+json</c>) and whose endpoint
/// carries no <see cref="IRequestSizeLimitMetadata"/> (<c>[RequestSizeLimit]</c>,
/// <c>[DisableRequestSizeLimit]</c>, or the minimal-API equivalents) is answered with
/// <c>413 Payload Too Large</c> when its declared <c>Content-Length</c> exceeds the limit, and
/// otherwise has the server's per-request body cap lowered to the limit, so a chunked body is cut off
/// with the same 413 once it crosses it. Every other request (a multipart upload, a form post, an
/// endpoint with its own limit) keeps the server's limit unchanged.
/// </summary>
/// <param name="next">The next middleware in the pipeline.</param>
/// <param name="configuration">The application configuration, read once for the limit.</param>
/// <remarks>
/// Runs after routing, because the decision reads the selected endpoint's metadata.
/// </remarks>
internal sealed class JsonRequestBodyLimitMiddleware(RequestDelegate next, IConfiguration configuration)
{
    /// <summary>The configuration key holding the JSON body ceiling, in bytes.</summary>
    internal const string MaxJsonBodyBytesConfigKey = "Api:MaxJsonBodyBytes";

    /// <summary>The JSON body ceiling when <see cref="MaxJsonBodyBytesConfigKey"/> is not set: 1 MiB.</summary>
    internal const long DefaultMaxJsonBodyBytes = 1024 * 1024;

    private readonly long _maxJsonBodyBytes = ResolveLimit(configuration);

    /// <summary>
    /// Applies the JSON body ceiling to the request when it is in scope, then continues the pipeline.
    /// </summary>
    /// <param name="context">The HTTP context for the current request.</param>
    /// <returns>A task representing the middleware execution.</returns>
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!IsInScope(context))
        {
            return next(context);
        }

        if (context.Request.ContentLength > _maxJsonBodyBytes)
        {
            return WritePayloadTooLargeAsync(context);
        }

        var bodySize = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySize is { IsReadOnly: false }
            && (bodySize.MaxRequestBodySize is null || bodySize.MaxRequestBodySize > _maxJsonBodyBytes))
        {
            bodySize.MaxRequestBodySize = _maxJsonBodyBytes;
        }

        return next(context);
    }

    /// <summary>
    /// Whether the request is a JSON request to an endpoint without its own size metadata.
    /// </summary>
    /// <param name="context">The request, after routing.</param>
    /// <returns><see langword="true"/> when the JSON ceiling applies.</returns>
    internal static bool IsInScope(HttpContext context) =>
        (context.Request.HasJsonContentType() || IsTextJson(context.Request.ContentType))
        && context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>() is null;

    /// <summary>
    /// Whether the content type is <c>text/json</c> (any parameters, such as a charset), which the
    /// MVC JSON input formatter accepts and <see cref="HttpRequestJsonExtensions.HasJsonContentType(HttpRequest)"/>
    /// does not match.
    /// </summary>
    /// <param name="contentType">The request's <c>Content-Type</c> header value.</param>
    /// <returns><see langword="true"/> for <c>text/json</c>.</returns>
    private static bool IsTextJson(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var mediaType)
        && mediaType.MediaType.Equals("text/json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads <see cref="MaxJsonBodyBytesConfigKey"/>, falling back to <see cref="DefaultMaxJsonBodyBytes"/>.
    /// </summary>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>The ceiling in bytes.</returns>
    /// <exception cref="InvalidOperationException">The configured value is not a positive number of bytes.</exception>
    internal static long ResolveLimit(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var configured = configuration.GetValue<long?>(MaxJsonBodyBytesConfigKey);
        if (configured is null)
        {
            return DefaultMaxJsonBodyBytes;
        }

        if (configured.Value <= 0)
        {
            throw new InvalidOperationException(
                $"{MaxJsonBodyBytesConfigKey} is {configured.Value.ToString(CultureInfo.InvariantCulture)}; the limit must be a positive number of bytes.");
        }

        return configured.Value;
    }

    /// <summary>
    /// Answers 413 with the same Problem Details the global exception handler writes for a body over
    /// an endpoint's own size limit, or with an empty body when no Problem Details service is registered.
    /// </summary>
    private static async Task WritePayloadTooLargeAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;

        // RequestServices is declared non-nullable but is null outside a request pipeline.
        IServiceProvider? requestServices = context.RequestServices;
        var problemDetailsService = requestServices?.GetService<IProblemDetailsService>();
        if (problemDetailsService is null)
        {
            return;
        }

        await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new ProblemDetails
            {
                Status = StatusCodes.Status413PayloadTooLarge,
                Title = "Payload Too Large",
                Detail = "The request body exceeds the size this endpoint accepts.",
            },
        }).ConfigureAwait(false);
    }
}
