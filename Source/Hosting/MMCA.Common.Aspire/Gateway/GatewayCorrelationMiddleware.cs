using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MMCA.Common.Aspire.Gateway;

/// <summary>
/// Stamps a correlation ID on every request entering the edge and echoes it back on the response.
/// <para>
/// This is the gateway twin of <c>MMCA.Common.API.Middleware.CorrelationIdMiddleware</c> and exists
/// precisely because that one cannot run here: it writes the ID onto a scoped
/// <c>ICorrelationContext</c>, which only a host that has registered the Common application
/// services owns. A reverse-proxy gateway forwards bytes; it has no application container and no
/// correlation context to populate. This middleware therefore takes NO dependency beyond the
/// <see cref="RequestDelegate"/>, which is what makes it safe to drop into a bare YARP host.
/// </para>
/// <para>
/// It writes the value onto the REQUEST headers (a usable caller-supplied value unchanged), so the
/// proxied request carries it downstream and the service-side <c>CorrelationIdMiddleware</c> adopts
/// the same ID instead of minting a second one. A caller-supplied value follows the service's rule
/// exactly: cut to <see cref="MaxLength"/> (the stored width), and replaced by a generated id when
/// it has a non-ASCII or control character (Kestrel refuses to echo one; <c>AddMmcaGateway</c> has
/// Kestrel read this one header as Latin-1, so such a value reaches here instead of an empty 400).
/// The response echo runs from <see cref="HttpResponse.OnStarting(Func{Task})"/>, so it survives a
/// proxied response whose headers are written by the forwarder.
/// </para>
/// </summary>
/// <param name="next">The next middleware in the pipeline.</param>
public sealed class GatewayCorrelationMiddleware(RequestDelegate next)
{
    /// <summary>
    /// The HTTP header name used for the correlation ID. Deliberately the same literal as
    /// <c>CorrelationIdMiddleware.HeaderName</c> in MMCA.Common.API: the two packages share no
    /// reference, and the whole point of the pair is that the edge and the services agree on it.
    /// </summary>
    public const string HeaderName = "X-Correlation-ID";

    /// <summary>
    /// The longest correlation id kept. Twin of <c>CorrelationIdMiddleware.MaxLength</c> in
    /// MMCA.Common.API (the persisted column width); the two packages share no reference, so the
    /// literal is repeated on purpose.
    /// </summary>
    internal const int MaxLength = 64;

    /// <summary>
    /// Only printable ASCII (space to tilde) from the first character to the last. <c>\z</c>, not
    /// <c>$</c>: <c>$</c> also matches before a trailing line feed, which would let one through.
    /// </summary>
    private const string PrintableAsciiPattern = @"\A[\x20-\x7E]*\z";

    /// <summary>The match timeout. The pattern cannot backtrack and the input is at most <see cref="MaxLength"/> characters, so it never fires.</summary>
    private static readonly TimeSpan PrintableAsciiTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Ensures the request carries a correlation ID, echoes it on the response, then invokes the
    /// rest of the pipeline.
    /// </summary>
    /// <param name="context">The HTTP context for the current request.</param>
    /// <returns>A task representing the middleware execution.</returns>
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var header = context.Request.Headers[HeaderName].FirstOrDefault();

        // The service's rule (CorrelationIdMiddleware.Sanitize), mirrored because the packages share
        // no reference: this echo runs from OnStarting after the forwarder copied the service's
        // headers, so the edge must forward and echo exactly what the service keeps and stores.
        // Prefer the W3C trace id for a generated one so the correlation ID and the distributed
        // trace line up; TraceIdentifier is the fallback when no Activity is running.
        var correlationId = (string.IsNullOrWhiteSpace(header) ? null : Sanitize(header))
            ?? Activity.Current?.TraceId.ToString()
            ?? context.TraceIdentifier;

        // Always written, so the request carries exactly the one value that is echoed: a usable caller
        // value is rewritten unchanged, and a header sent several times collapses to that one value.
        context.Request.Headers[HeaderName] = correlationId;

        var echoed = correlationId;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = echoed;
            return Task.CompletedTask;
        });

        return next(context);
    }

    /// <summary>
    /// Cuts a caller-supplied id to <see cref="MaxLength"/> characters and keeps it only when every
    /// character is printable ASCII (the service's rule).
    /// </summary>
    /// <param name="value">The header value.</param>
    /// <returns>The value, at most <see cref="MaxLength"/> characters long, or null when it cannot be echoed.</returns>
    private static string? Sanitize(string value)
    {
        var cut = value.Length > MaxLength ? value[..MaxLength] : value;

        // A plain Regex.IsMatch rather than [GeneratedRegex] or a character loop: SAST tools
        // (Snyk Code) recognize this call as the header sanitizer, and the other forms of the
        // same check are reported as HTTP response splitting (CWE-113).
        return Regex.IsMatch(cut, PrintableAsciiPattern, RegexOptions.CultureInvariant, PrintableAsciiTimeout) ? cut : null;
    }
}

/// <summary>Pipeline extension for <see cref="GatewayCorrelationMiddleware"/>.</summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "False positive: with extension(T) blocks, CA1708 flags the compiler-generated grouping members as case-colliding. No user-visible identifier differs only by case.")]
public static class GatewayCorrelationExtensions
{
    extension(IApplicationBuilder app)
    {
        /// <summary>
        /// Adds <see cref="GatewayCorrelationMiddleware"/> to the request pipeline. Call it FIRST,
        /// before the proxy/forwarder is mapped, so the ID is on the request the gateway forwards.
        /// </summary>
        /// <returns>The same application builder for chaining.</returns>
        public IApplicationBuilder UseGatewayCorrelation()
        {
            ArgumentNullException.ThrowIfNull(app);
            return app.UseMiddleware<GatewayCorrelationMiddleware>();
        }
    }
}
