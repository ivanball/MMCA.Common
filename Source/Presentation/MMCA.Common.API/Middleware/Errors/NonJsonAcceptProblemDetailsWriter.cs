using System.Net.Mime;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace MMCA.Common.API.Middleware.Errors;

/// <summary>
/// Answers an error in JSON to a caller whose <c>Accept</c> header leaves JSON out. The framework's own
/// writer refuses such a request, and an exception handler that wrote nothing counts as not having
/// handled the exception: a 409 or a 400 then reached the caller as a bare 500.
/// </summary>
/// <remarks>
/// It takes only the requests the other writers refuse, so its place in the registration order does not
/// matter, and it hands the work back to them by restating <c>Accept</c>: titles, trace id and the
/// host's <c>CustomizeProblemDetails</c> stay theirs. Nothing reads the header after the error answer.
/// </remarks>
internal sealed class NonJsonAcceptProblemDetailsWriter : IProblemDetailsWriter
{
    private static readonly MediaTypeHeaderValue Json = new(MediaTypeNames.Application.Json);
    private static readonly MediaTypeHeaderValue ProblemJson = new(MediaTypeNames.Application.ProblemJson);

    /// <inheritdoc />
    public bool CanWrite(ProblemDetailsContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var accept = new RequestHeaders(context.HttpContext.Request.Headers).Accept;
        return accept.Count > 0 && !accept.Any(value => Json.IsSubsetOf(value) || ProblemJson.IsSubsetOf(value));
    }

    /// <inheritdoc />
    public async ValueTask WriteAsync(ProblemDetailsContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var http = context.HttpContext;
        http.Request.Headers.Accept = MediaTypeNames.Application.ProblemJson;
        await http.RequestServices.GetRequiredService<IProblemDetailsService>().WriteAsync(context).ConfigureAwait(false);
    }
}
