using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Infrastructure.Auth;

namespace MMCA.Common.API.Startup.Endpoints;

/// <summary>
/// Maps a minimal OpenID Connect discovery document at
/// <c>/.well-known/openid-configuration</c>. The JWT bearer middleware in downstream
/// services fetches this when <c>AddForwardedJwtBearer</c> sets an
/// <see cref="Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions.Authority"/>.
/// The response contains just enough for token validation: the <c>issuer</c> and
/// <c>jwks_uri</c> fields.
/// <para>
/// When <c>Jwt:Issuer</c> is not configured (non-Identity services), the endpoint
/// returns <c>404 Not Found</c> — safe because no downstream service points its
/// authority at a non-Identity host.
/// </para>
/// </summary>
public static class OidcDiscoveryEndpointExtensions
{
    /// <summary>
    /// Default OpenID Configuration path per RFC 8615 (well-known URIs).
    /// </summary>
    public const string DefaultOidcDiscoveryPath = "/.well-known/openid-configuration";

    private static readonly string[] ResponseTypesSupported = ["token"];
    private static readonly string[] SubjectTypesSupported = ["public"];
    private static readonly string[] DefaultSigningAlgsSupported = ["RS256"];

    /// <summary>
    /// OIDC discovery field names are snake_case per RFC 8414. Disabling the naming
    /// policy preserves the exact C# property names (already OIDC snake_case) —
    /// without this, <c>Results.Json</c> would camelCase <c>jwks_uri</c> to
    /// <c>"jwksUri"</c>, which <c>OpenIdConnectConfigurationRetriever</c> would not
    /// recognise.
    /// </summary>
    private static readonly JsonSerializerOptions OidcJsonOptions = new()
    {
        PropertyNamingPolicy = null,
    };

    extension(IEndpointRouteBuilder endpoints)
    {
        /// <summary>
        /// Maps the OpenID Connect discovery endpoint at <see cref="DefaultOidcDiscoveryPath"/>.
        /// Returns the JWT issuer and JWKS URI so downstream services can discover signing
        /// keys automatically. Anonymous access is required because the middleware fetches
        /// this document before any token is available. The document is serialized once per
        /// configured issuer and reused, advertises in <c>id_token_signing_alg_values_supported</c> the
        /// algorithms of the keys the registered <see cref="IJwksProvider"/> publishes (RS256 when none),
        /// is served with <c>Cache-Control: public, max-age=300</c>, and
        /// the endpoint requires the <c>wellknown</c> rate-limit policy (<c>AddCommonRateLimiting</c>
        /// registers it), as <c>MapJwksEndpoint</c> does.
        /// </summary>
        /// <returns>The endpoint route builder for chaining.</returns>
        public IEndpointRouteBuilder MapOidcDiscoveryEndpoint()
        {
            var cache = new SerializedDocumentCache();

            endpoints.MapGet(DefaultOidcDiscoveryPath, (HttpContext context, IConfiguration configuration) =>
            {
                var issuer = configuration["Jwt:Issuer"];
                if (string.IsNullOrWhiteSpace(issuer))
                {
                    return Results.NotFound();
                }

                context.Response.Headers.CacheControl = JwksEndpointExtensions.DiscoveryCacheControl;
                return Results.Text(
                    cache.Serialize(issuer, context.RequestServices.GetService<IJwksProvider>()),
                    "application/json; charset=utf-8");
            })
            .AllowAnonymous()
            .RequireRateLimiting(WebApplicationBuilderExtensions.RateLimitPolicyWellKnown);

            return endpoints;
        }
    }

    /// <summary>
    /// Holds the serialized document for the last issuer it was built for. The issuer comes from
    /// configuration, so the document is rebuilt only if that value changes.
    /// </summary>
    private sealed class SerializedDocumentCache
    {
        private Entry? _entry;

        public string Serialize(string issuer, IJwksProvider? jwksProvider)
        {
            var entry = Volatile.Read(ref _entry);
            if (entry is not null && string.Equals(entry.Issuer, issuer, StringComparison.Ordinal))
            {
                return entry.Json;
            }

            // A race between two first requests builds the document twice and keeps either result:
            // both are the same document.
            entry = new Entry(issuer, BuildDocument(issuer, SigningAlgorithms(jwksProvider)));
            Volatile.Write(ref _entry, entry);
            return entry.Json;
        }

        /// <summary>
        /// Builds the discovery document for <paramref name="issuer"/>.
        /// </summary>
        /// <param name="issuer">The configured, non-blank <c>Jwt:Issuer</c>.</param>
        /// <param name="signingAlgorithms">The algorithms of the published signing keys.</param>
        /// <returns>The serialized document.</returns>
        private static string BuildDocument(string issuer, string[] signingAlgorithms)
        {
            // Derive jwks_uri from the configured issuer (the canonical public URL of the
            // platform — typically the gateway, e.g. https://localhost:6001). Computing it
            // from the inbound request is unreliable: Aspire/DCP fronts the Identity service
            // on per-launchSettings ports and rewrites Host via X-Forwarded-Host to those
            // canonical ports (e.g. localhost:56003), which downstream callers can't always
            // reach. Reusing the issuer keeps issuer + jwks_uri origin-aligned (a common
            // requirement for OIDC clients) and routes JWKS fetches through the same gateway
            // that fronts /Auth — so a single forwarder rule for /.well-known/* covers it.
            var jwksUri = $"{issuer.TrimEnd('/')}{JwksEndpointExtensions.DefaultJwksPath}";

            return JsonSerializer.Serialize(new
            {
                issuer,
                jwks_uri = jwksUri,
                response_types_supported = ResponseTypesSupported,
                subject_types_supported = SubjectTypesSupported,
                id_token_signing_alg_values_supported = signingAlgorithms,
            }, OidcJsonOptions);
        }

        /// <summary>
        /// The distinct <c>alg</c> values of the keys the JWKS publishes, current key first, so a
        /// rotation to PS256 or ES384 is advertised; RS256 when no provider or no key is configured.
        /// </summary>
        /// <param name="jwksProvider">The host's JWKS provider, if registered.</param>
        /// <returns>The algorithm names.</returns>
        private static string[] SigningAlgorithms(IJwksProvider? jwksProvider)
        {
            var algorithms = jwksProvider?.GetJsonWebKeySet().Keys
                .Select(key => key.Alg)
                .Where(alg => !string.IsNullOrWhiteSpace(alg))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            return algorithms is { Length: > 0 } ? algorithms : DefaultSigningAlgsSupported;
        }

        private sealed record Entry(string Issuer, string Json);
    }
}
