using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.Infrastructure.Auth;

namespace MMCA.Common.API.Startup.Endpoints;

/// <summary>
/// Maps the <c>/.well-known/jwks.json</c> endpoint that exposes the active
/// <see cref="JsonWebKeySet"/> of the Identity service. Other services point their
/// JWT bearer middleware at this endpoint via <c>AddForwardedJwtBearer</c>.
/// </summary>
public static class JwksEndpointExtensions
{
    /// <summary>
    /// Default JWKS path per RFC 7517 / RFC 8615 (well-known URIs).
    /// </summary>
    public const string DefaultJwksPath = "/.well-known/jwks.json";

    /// <summary>
    /// The <c>Cache-Control</c> value both discovery documents (JWKS and OpenID configuration) are
    /// served with: five minutes, publicly cacheable, so an ingress or a validator absorbs repeats.
    /// Keys change only when the process restarts with new configuration, and a rotation keeps the
    /// previous key published as an additional key, so a five-minute-old copy still validates.
    /// </summary>
    internal const string DiscoveryCacheControl = "public, max-age=300";

    extension(IEndpointRouteBuilder endpoints)
    {
        /// <summary>
        /// Maps the JWKS endpoint at <see cref="DefaultJwksPath"/>. The endpoint resolves
        /// <see cref="IJwksProvider"/> from DI and serializes the result as
        /// <c>application/json</c>, once per key set: the serialized document is reused for as long
        /// as the provider returns the same key set instance. Anonymous access is allowed because
        /// JWKS is a public endpoint by definition: clients fetch it before they have a token. The
        /// response carries <c>Cache-Control: public, max-age=300</c>, and the endpoint requires
        /// the <c>wellknown</c> rate-limit policy (<c>AddCommonRateLimiting</c> registers it), so a
        /// host that runs <c>UseRateLimiter</c> must call <c>AddCommonRateLimiting</c>.
        /// </summary>
        /// <returns>The endpoint route builder for chaining.</returns>
        public IEndpointRouteBuilder MapJwksEndpoint()
        {
            var cache = new SerializedKeySetCache();

            endpoints.MapGet(DefaultJwksPath, (HttpContext context, IJwksProvider provider) =>
            {
                var json = cache.Serialize(provider.GetJsonWebKeySet());
                context.Response.ContentType = "application/json; charset=utf-8";
                context.Response.Headers.CacheControl = DiscoveryCacheControl;
                return context.Response.WriteAsync(json);
            })
            .AllowAnonymous()
            .RequireRateLimiting(WebApplicationBuilderExtensions.RateLimitPolicyWellKnown);

            return endpoints;
        }
    }

    /// <summary>
    /// Holds the serialized form of the last key set the provider returned. A different key set
    /// instance (a provider that rebuilt its keys) is serialized again; the same instance is not.
    /// </summary>
    private sealed class SerializedKeySetCache
    {
        private Entry? _entry;

        public string Serialize(JsonWebKeySet keySet)
        {
            var entry = Volatile.Read(ref _entry);
            if (entry is not null && ReferenceEquals(entry.KeySet, keySet))
            {
                return entry.Json;
            }

            // A race between two first requests serializes twice and keeps either result: both
            // are the same document.
            entry = new Entry(keySet, JsonSerializer.Serialize(keySet));
            Volatile.Write(ref _entry, entry);
            return entry.Json;
        }

        private sealed record Entry(JsonWebKeySet KeySet, string Json);
    }
}
