using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using MMCA.Common.API.Middleware;
using MMCA.Common.API.Startup.Endpoints;

namespace MMCA.Common.API.Startup.Pipeline;

/// <summary>
/// Builds the ordered list of named steps that <c>UseCommonMiddlewarePipeline</c> applies to a
/// <see cref="WebApplication"/>. <see cref="CreateDefault"/> seeds the framework pipeline; a host
/// then inserts, replaces, or removes steps by name and <see cref="Build"/> re-checks the
/// load-bearing adjacencies, so a customized pipeline fails at startup rather than misordering
/// silently.
/// </summary>
public sealed class MiddlewarePipelineBuilder
{
    private readonly List<MiddlewarePipelineStep> _steps;

    private MiddlewarePipelineBuilder(List<MiddlewarePipelineStep> steps) => _steps = steps;

    /// <summary>
    /// The names of the steps currently in the pipeline, in the order they will be applied.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S2365:Properties should not make collection or array copies", Justification = "Public API shape kept; the copy is a deliberate snapshot that later Insert/Replace/Remove calls do not mutate.")]
    public IReadOnlyList<string> StepNames => [.. _steps.Select(step => step.Name)];

    /// <summary>
    /// Creates a builder seeded with the framework's default edge pipeline, in the order documented
    /// on <see cref="MiddlewarePipelineStepNames"/>.
    /// </summary>
    /// <returns>A builder holding the default steps.</returns>
    public static MiddlewarePipelineBuilder CreateDefault() =>
        new(
        [
            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.ExceptionHandler,
                static app => app.UseExceptionHandler()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.CorrelationId,
                static app => app.UseMiddleware<CorrelationIdMiddleware>()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.RequestLocalization,
                // Set CurrentUICulture for the request (ADR-027) so edge error localization and any
                // culture-aware formatting run under the caller's culture. The UI forwards the active
                // culture as Accept-Language (the default providers include that header + the cookie).
                static app => app.UseCommonRequestLocalization()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.ForwardedHeaders,
                // Cloud reverse proxies (Azure Container Apps, AWS ALB, etc.) use internal IPs that
                // are not in the default KnownProxies/KnownIPNetworks allow-lists, so the shared
                // posture clears them; UI hosts take the same options via UseCommonUiForwardedHeaders.
                static app => app.UseForwardedHeaders(CommonForwardedHeaders.Create())),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.HttpsRedirection,
                // HTTPS redirect runs for browser/REST traffic only. gRPC clients use HTTP/2
                // cleartext (h2c) on the HTTP endpoint of extracted services: Aspire's project-
                // resource service discovery doesn't reliably expose an https key, so the resolver
                // hands out the http URL. Issuing a 307 redirect on those requests breaks the gRPC
                // call (the client retries against HTTPS, which then has its own issues).
                //
                // SECURITY (SEC-Common-44): the exemption is keyed on the NEGOTIATED PROTOCOL, not
                // on the request's Content-Type. This step runs before UseRouting, so no endpoint
                // metadata exists here; what does exist is the protocol Kestrel negotiated, which no
                // header can fake. h2c (HTTP/2 without TLS) is exactly the gRPC-over-cleartext case,
                // and every browser-reachable request is HTTP/1.1 or HTTP/2-over-TLS, so it keeps
                // being redirected instead of being served plaintext on a forged header.
                static app => app.UseWhen(
                    static ctx => !MiddlewarePipelineBuilder.IsCleartextHttp2(ctx),
                    builder => builder.UseHttpsRedirection())),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.ResponseCompression,
                static app => app.UseResponseCompression()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.Routing,
                static app => app.UseRouting()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.JsonBodySizeLimit,
                // After routing: the ceiling applies only to an endpoint that states no request size
                // of its own, which is endpoint metadata. Ahead of everything that reads the body.
                static app => app.UseMiddleware<JsonRequestBodyLimitMiddleware>()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.Cors,
                static app => app.UseCors(app.Environment.IsDevelopment()
                    ? WebApplicationBuilderExtensions.CorsPolicyAllowAll
                    : WebApplicationBuilderExtensions.CorsPolicyAllowSpecificOrigins)),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.Authentication,
                static app => app.UseAuthentication()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.TenantResolution,
                // Immediately after authentication, and that order is load-bearing: the claim strategy
                // reads HttpContext.User, which carries the token's claims only once authentication has
                // run. Registered unconditionally and inert unless the host called AddMultiTenancy and
                // set Tenancy:Enabled (the SoftDeletedUserMiddleware precedent).
                static app => app.UseMiddleware<TenantResolutionMiddleware>()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.RateLimiting,
                // Rate limiting runs AFTER authentication on purpose (ADR-019): GlobalRateLimitPartition
                // partitions by the authenticated principal and routes anonymous traffic (except a
                // real-time hub path, metered per client IP) down a NoLimiter branch, so HttpContext.User must already be populated here, otherwise every request
                // looks anonymous and the per-user cap never engages.
                static app => app.UseRateLimiter()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.SoftDeletedUserFilter,
                static app => app.UseMiddleware<SoftDeletedUserMiddleware>()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.ViewAsGuard,
                // Read-only view-as (ADR-137): after authentication, so act_sub is on the principal, and
                // after routing, so the end-view-as action's metadata is readable. Always added, enabled
                // or not: with ViewAs:Enabled false it refuses every view-as token, so one minted
                // before the switch was turned off cannot reach a write. An ordinary request pays one
                // claim lookup.
                static app => app.UseMiddleware<ViewAsGuardMiddleware>()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.Authorization,
                static app => app.UseAuthorization()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.OutputCache,
                static app => app.UseOutputCache()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.JwksEndpoint,
                // Always-mapped JWKS + OIDC discovery endpoints. Returns an empty key set
                // (JWKS) when the Identity service's RSA publishing is not configured, and 404
                // (OIDC discovery) when Jwt:Issuer is not set, so non-Identity services incur no behavior change.
                // Identity services flip JwksSettings.Enabled = true and provide the public key
                // (RsaPublicKeyPem or RsaPublicKeyPath, EcPublicKeyPem for ES384) to publish their signing key for downstream services to fetch via AddForwardedJwtBearer.
                static app => app.MapJwksEndpoint()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.OidcDiscoveryEndpoint,
                static app => app.MapOidcDiscoveryEndpoint()),

            new MiddlewarePipelineStep(
                MiddlewarePipelineStepNames.Controllers,
                static app => app.MapControllers()),
        ]);

    /// <summary>Inserts <paramref name="step"/> immediately before the step named <paramref name="anchor"/>.</summary>
    /// <param name="anchor">The name of the existing step to insert before.</param>
    /// <param name="step">The step to insert.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// No step is named <paramref name="anchor"/>, or a step already carries
    /// <paramref name="step"/>'s name.
    /// </exception>
    public MiddlewarePipelineBuilder InsertBefore(string anchor, MiddlewarePipelineStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var index = RequireIndexOf(anchor, nameof(anchor));
        RequireUniqueName(step.Name, nameof(step));
        _steps.Insert(index, step);
        return this;
    }

    /// <summary>Inserts <paramref name="step"/> immediately after the step named <paramref name="anchor"/>.</summary>
    /// <param name="anchor">The name of the existing step to insert after.</param>
    /// <param name="step">The step to insert.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// No step is named <paramref name="anchor"/>, or a step already carries
    /// <paramref name="step"/>'s name.
    /// </exception>
    public MiddlewarePipelineBuilder InsertAfter(string anchor, MiddlewarePipelineStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var index = RequireIndexOf(anchor, nameof(anchor));
        RequireUniqueName(step.Name, nameof(step));
        _steps.Insert(index + 1, step);
        return this;
    }

    /// <summary>
    /// Replaces the step named <paramref name="name"/> with <paramref name="step"/>, keeping its
    /// position. The replacement may carry a different name.
    /// </summary>
    /// <param name="name">The name of the existing step to replace.</param>
    /// <param name="step">The replacement step.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// No step is named <paramref name="name"/>, or another step already carries
    /// <paramref name="step"/>'s name.
    /// </exception>
    public MiddlewarePipelineBuilder Replace(string name, MiddlewarePipelineStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var index = RequireIndexOf(name, nameof(name));

        if (_steps.Exists(existing => !string.Equals(existing.Name, name, StringComparison.Ordinal)
            && string.Equals(existing.Name, step.Name, StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                $"A middleware pipeline step named '{step.Name}' already exists. Step names must be unique.",
                nameof(step));
        }

        _steps[index] = step;
        return this;
    }

    /// <summary>Removes the step named <paramref name="name"/>.</summary>
    /// <param name="name">The name of the step to remove.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">No step is named <paramref name="name"/>.</exception>
    public MiddlewarePipelineBuilder Remove(string name)
    {
        var index = RequireIndexOf(name, nameof(name));
        _steps.RemoveAt(index);
        return this;
    }

    /// <summary>
    /// Validates the load-bearing adjacencies and returns the ordered steps. An invariant binds only
    /// when both of the steps it names are still present, so a host that drops a whole capability
    /// (both members of a pair) stays legal. The invariants are:
    /// <list type="bullet">
    /// <item><description>
    /// <c>Authentication</c> runs immediately before <c>TenantResolution</c>: the tenant claim
    /// strategy reads <c>HttpContext.User</c>.
    /// </description></item>
    /// <item><description>
    /// <c>Authentication</c> runs before <c>RateLimiting</c> (ADR-019): the global partition keys on
    /// the authenticated principal, so an unauthenticated pipeline sees every request as anonymous.
    /// </description></item>
    /// <item><description>
    /// <c>ForwardedHeaders</c> runs before <c>HttpsRedirection</c>: the redirect decision must see
    /// the proxy-reported scheme, not the internal one.
    /// </description></item>
    /// <item><description>
    /// <c>Authentication</c> runs before <c>SoftDeletedUserFilter</c> and before <c>ViewAsGuard</c>:
    /// both read the authenticated principal (the subject, and the view-as <c>act_sub</c> claim), so
    /// either one ahead of authentication sees every request as anonymous and lets it through.
    /// </description></item>
    /// <item><description>
    /// <c>Routing</c> runs before <c>ViewAsGuard</c>: the guard reads the selected endpoint's metadata
    /// to let the end-view-as action through, and before routing there is no endpoint to read.
    /// </description></item>
    /// </list>
    /// </summary>
    /// <returns>The validated steps, in the order they are to be applied.</returns>
    /// <exception cref="InvalidOperationException">An invariant is violated; the message names it.</exception>
    public IReadOnlyList<MiddlewarePipelineStep> Build()
    {
        RequireImmediatelyBefore(
            MiddlewarePipelineStepNames.Authentication,
            MiddlewarePipelineStepNames.TenantResolution,
            "the tenant claim strategy reads HttpContext.User, which carries the token's claims only once authentication has run");

        RequirePrecedes(
            MiddlewarePipelineStepNames.Authentication,
            MiddlewarePipelineStepNames.RateLimiting,
            "GlobalRateLimitPartition keys on the authenticated principal (ADR-019); without authentication first, every request looks anonymous and the per-user cap never engages");

        RequirePrecedes(
            MiddlewarePipelineStepNames.ForwardedHeaders,
            MiddlewarePipelineStepNames.HttpsRedirection,
            "the redirect decision must see the proxy-reported scheme from X-Forwarded-Proto, not the internal transport scheme");

        RequirePrecedes(
            MiddlewarePipelineStepNames.Authentication,
            MiddlewarePipelineStepNames.SoftDeletedUserFilter,
            "the soft-deleted-user check reads the authenticated subject; ahead of authentication every request looks anonymous and a deleted user's live token passes");

        RequirePrecedes(
            MiddlewarePipelineStepNames.Authentication,
            MiddlewarePipelineStepNames.ViewAsGuard,
            "the view-as guard reads the act_sub claim (ADR-137); ahead of authentication no request carries it and a view-as token reaches non-command writes");

        RequirePrecedes(
            MiddlewarePipelineStepNames.Routing,
            MiddlewarePipelineStepNames.ViewAsGuard,
            "the view-as guard reads the selected endpoint's metadata to let the end-view-as action through, and before routing no endpoint is selected");

        return [.. _steps];
    }

    private int IndexOf(string name) =>
        _steps.FindIndex(step => string.Equals(step.Name, name, StringComparison.Ordinal));

    private int RequireIndexOf(string name, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A middleware pipeline step name is required.", parameterName);
        }

        var index = IndexOf(name);

        if (index < 0)
        {
            throw new ArgumentException(
                $"No middleware pipeline step named '{name}' exists. Known steps: {string.Join(", ", StepNames)}.",
                parameterName);
        }

        return index;
    }

    private void RequireUniqueName(string name, string parameterName)
    {
        if (IndexOf(name) >= 0)
        {
            throw new ArgumentException(
                $"A middleware pipeline step named '{name}' already exists. Step names must be unique.",
                parameterName);
        }
    }

    private void RequireImmediatelyBefore(string first, string second, string rationale)
    {
        var firstIndex = IndexOf(first);
        var secondIndex = IndexOf(second);

        // The invariant binds only when both steps are present: removing a whole capability is legal.
        if (firstIndex < 0 || secondIndex < 0 || secondIndex == firstIndex + 1)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Middleware pipeline invariant violated: '{first}' must run immediately before '{second}' ({rationale}). Current order: {string.Join(" -> ", StepNames)}.");
    }

    private void RequirePrecedes(string first, string second, string rationale)
    {
        var firstIndex = IndexOf(first);
        var secondIndex = IndexOf(second);

        // The invariant binds only when both steps are present: removing a whole capability is legal.
        if (firstIndex < 0 || secondIndex < 0 || firstIndex < secondIndex)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Middleware pipeline invariant violated: '{first}' must run before '{second}' ({rationale}). Current order: {string.Join(" -> ", StepNames)}.");
    }

    /// <summary>
    /// Whether the request arrived over HTTP/2 without TLS (h2c), the one profile the framework's
    /// gRPC transport uses on an extracted service's cleartext endpoint.
    /// </summary>
    /// <param name="httpContext">The request, before routing.</param>
    /// <returns><see langword="true"/> when the negotiated protocol is HTTP/2 or later over plaintext.</returns>
    /// <remarks>
    /// Public so a host that rebuilds the HTTPS-redirection step keeps the same predicate rather
    /// than reintroducing the forgeable Content-Type check this replaced (SEC-Common-44). The
    /// protocol is settled by Kestrel during connection setup and is not influenced by any header.
    /// </remarks>
    public static bool IsCleartextHttp2(Microsoft.AspNetCore.Http.HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        return !httpContext.Request.IsHttps
            && Microsoft.AspNetCore.Http.HttpProtocol.IsHttp2(httpContext.Request.Protocol);
    }
}
