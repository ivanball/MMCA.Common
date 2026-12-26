using Asp.Versioning;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.API.Caching;

/// <summary>
/// Output-cache policy for public, user-independent GET endpoints that must stay cacheable
/// even when the request carries an <c>Authorization</c> header.
/// <para>
/// The framework's UI attaches a Bearer token to every outgoing API request, including reads
/// of <c>[AllowAnonymous]</c> endpoints whose payload is identical for every caller. The
/// built-in default policy refuses to serve or store cached responses for any request with
/// an <c>Authorization</c> header, so for logged-in users those endpoints bypass the output
/// cache entirely and every read lands on the database. This policy replaces the default for
/// such endpoints: it caches GET/HEAD responses regardless of the caller's auth state.
/// </para>
/// <para>
/// Like the built-in default policy, the cache key varies by every query-string parameter
/// (<c>CacheVaryByRules.QueryKeys = "*"</c>) — search, paging, filtering, and field-projection
/// variants of the same path each get their own entry.
/// </para>
/// <para>
/// HOST: apply this policy ONLY to endpoints whose response does not depend on the host name the
/// request arrived with. The key leaves the host out, so a server-rendered UI calling by an internal
/// name, a phone calling by the public name and the startup warm-up calling <c>localhost</c> share one
/// entry, and a response that carries the request's host (an absolute link, a per-host brand) would be
/// replayed to callers of every other host. The scheme stays in the key, so <c>http</c> and
/// <c>https</c> callers hold an entry each.
/// </para>
/// <para>
/// SECURITY: apply this policy ONLY to endpoints whose response does not depend on the
/// caller's identity — a cached response is served verbatim to every subsequent caller.
/// When an endpoint returns an elevated payload for a privileged role (e.g. administrators see
/// unpublished rows), pass that role via <c>bypassRoles</c>: callers in a bypass
/// role skip the cache entirely (no lookup, no storage), so their elevated responses are
/// never cached and they always read fresh, while every other caller's identical payload
/// stays cacheable. When the elevated payload is gated by a permission rather than a fixed role,
/// pass that permission via <c>bypassPermissions</c> instead: any caller holding it (by claim, by
/// role, or by a stored grant) skips the cache the same way. Responses that set cookies or return
/// non-200 status codes are never stored.
/// </para>
/// <para>
/// SECURITY (tenancy): when a tenant has been resolved for the request the cache key varies by it,
/// so one tenant's rows can never be served to another from the shared entry. That vary rule is a
/// backstop, not a licence: an endpoint whose payload depends on the caller (rather than only on
/// the tenant) still must not use this policy.
/// </para>
/// <para>
/// API versioning: on a host that versions its API (<c>AddCommonApiVersioning</c>, header-based) the
/// cache key varies by the RESOLVED version, so a v1 body is never replayed to a v2 request on the same
/// path. The raw header is not the key: an absent header, <c>1</c> and <c>1.0</c> all resolve to the
/// same version and share one entry. A request whose version cannot be read (an ambiguous or
/// unparseable value) is neither served from nor stored into the cache.
/// </para>
/// </summary>
public sealed class PublicEndpointOutputCachePolicy : IOutputCachePolicy
{
    /// <summary>
    /// The <c>VaryByValues</c> key the resolved tenant is stamped under, mirroring the
    /// <c>t:{tenantId}</c> prefix the caching CQRS decorators use.
    /// </summary>
    private const string TenantVaryByKey = "t";

    /// <summary>The <c>VaryByValues</c> key the resolved API version is stamped under.</summary>
    private const string ApiVersionVaryByKey = "v";

    private readonly TimeSpan _expiration;
    private readonly string[] _bypassRoles;
    private readonly string[] _bypassPermissions;
    private readonly string[] _tags;

    /// <summary>Initializes the policy with an expiration and invalidation tags.</summary>
    /// <param name="expiration">How long a cached response stays valid.</param>
    /// <param name="tags">Tags for targeted eviction via <c>IOutputCacheStore.EvictByTagAsync</c>.</param>
    public PublicEndpointOutputCachePolicy(TimeSpan expiration, params string[] tags)
        : this(expiration, [], [], tags)
    {
    }

    /// <summary>Initializes the policy with an expiration, cache-bypassing roles, and invalidation tags.</summary>
    /// <param name="expiration">How long a cached response stays valid.</param>
    /// <param name="bypassRoles">Roles whose callers skip the cache entirely (no lookup, no storage) —
    /// use for roles that receive an elevated, identity-dependent payload from the endpoint.</param>
    /// <param name="tags">Tags for targeted eviction via <c>IOutputCacheStore.EvictByTagAsync</c>.</param>
    public PublicEndpointOutputCachePolicy(TimeSpan expiration, string[] bypassRoles, string[] tags)
        : this(expiration, bypassRoles, [], tags)
    {
    }

    /// <summary>
    /// Initializes the policy with an expiration, cache-bypassing roles, cache-bypassing permissions,
    /// and invalidation tags.
    /// </summary>
    /// <param name="expiration">How long a cached response stays valid.</param>
    /// <param name="bypassRoles">Roles whose callers skip the cache entirely (no lookup, no storage).</param>
    /// <param name="bypassPermissions">
    /// Permissions whose holders skip the cache entirely (no lookup, no storage), evaluated exactly as
    /// the permission authorization handler evaluates them: a permission claim on the token, or a role
    /// the registered <see cref="IPermissionRegistry"/> grants it to (stored grants included). Use it
    /// when the endpoint's elevated payload is gated by a permission rather than by a fixed role, so a
    /// role that is granted the permission later is bypassed too.
    /// </param>
    /// <param name="tags">Tags for targeted eviction via <c>IOutputCacheStore.EvictByTagAsync</c>.</param>
    public PublicEndpointOutputCachePolicy(TimeSpan expiration, string[] bypassRoles, string[] bypassPermissions, string[] tags)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(expiration, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(bypassRoles);
        ArgumentNullException.ThrowIfNull(bypassPermissions);
        ArgumentNullException.ThrowIfNull(tags);

        _expiration = expiration;
        _bypassRoles = bypassRoles;
        _bypassPermissions = bypassPermissions;
        _tags = tags;
    }

    /// <inheritdoc />
    ValueTask IOutputCachePolicy.CacheRequestAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        // Mirrors the built-in default policy MINUS the Authorization-header / authenticated-
        // identity bail-out: the response is user-independent by contract (see class docs).
        // Callers in a bypass role, or holding a bypass permission, get the default-policy behavior
        // back: no lookup, no storage.
        var versionReadable = TryResolveApiVersionKey(context.HttpContext, out var apiVersionKey);
        var attemptOutputCaching = IsCacheableRequest(context.HttpContext.Request)
            && versionReadable
            && !IsBypassedCaller(context.HttpContext);
        context.EnableOutputCaching = true;
        context.AllowCacheLookup = attemptOutputCaching;
        context.AllowCacheStorage = attemptOutputCaching;

        // No request coalescing. With locking on, concurrent misses for the same key wait on the
        // first request's execution, which runs under that request's RequestAborted token, so one
        // client disconnecting cancels the shared query and every waiter answers 500 with a
        // TaskCanceledException. The cost is that simultaneous misses each run the query once.
        context.AllowLocking = false;
        context.ResponseExpirationTimeSpan = _expiration;

        // Same rule as the built-in default policy: every query-string variant of the path
        // (search, paging, filters, field projections) is its own cache entry.
        context.CacheVaryByRules.QueryKeys = "*";

        // The response is host-independent by contract (see class docs), and callers reach the same
        // service by different names.
        context.CacheVaryByRules.VaryByHost = false;

        // SECURITY: on a multi-tenant host the same path and query mean different rows per tenant,
        // and the entry is shared, so the resolved tenant has to be part of the key. Tenant
        // resolution runs before output caching in the framework pipeline, so the value is already
        // there; an unresolved tenant (single-tenant host, background call) adds nothing.
        var tenantId = context.HttpContext.RequestServices?.GetService<ITenantContext>()?.TenantId;
        if (!string.IsNullOrEmpty(tenantId))
        {
            context.CacheVaryByRules.VaryByValues[TenantVaryByKey] = tenantId;
        }

        // Versioning is header-based, and the cache key is scheme, path and query, so without this a v1 body
        // would be replayed to a v2 request (and the reverse) once a cached endpoint serves two versions.
        if (apiVersionKey is not null)
        {
            context.CacheVaryByRules.VaryByValues[ApiVersionVaryByKey] = apiVersionKey;
        }

        foreach (var tag in _tags)
            context.Tags.Add(tag);

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    ValueTask IOutputCachePolicy.ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellation)
        => ValueTask.CompletedTask;

    /// <inheritdoc />
    ValueTask IOutputCachePolicy.ServeResponseAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        var response = context.HttpContext.Response;

        // Never store responses that set cookies or are not plain 200s (same rule as the
        // built-in default policy).
        if (!StringValues.IsNullOrEmpty(response.Headers.SetCookie)
            || response.StatusCode != StatusCodes.Status200OK)
        {
            context.AllowCacheStorage = false;
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Resolves the request's API version to a normalized cache-key value. A host that does not version
    /// its API (no <see cref="IApiVersionReader"/> registered) yields <see langword="null"/> and keeps its
    /// key unchanged; an absent version resolves to the configured default, so it shares the entry of an
    /// explicit request for that version.
    /// </summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="versionKey">The normalized version, or <see langword="null"/> when the host does not version.</param>
    /// <returns><see langword="false"/> when the request names a version that cannot be read.</returns>
    private static bool TryResolveApiVersionKey(HttpContext httpContext, out string? versionKey)
    {
        versionKey = null;
        var services = httpContext.RequestServices;
        if (services?.GetService<IApiVersionReader>() is null)
        {
            return true;
        }

        var feature = httpContext.ApiVersioningFeature;
        ApiVersion? version;
        try
        {
            version = feature.RequestedApiVersion;
            if (version is null && feature.RawRequestedApiVersion is not null)
            {
                // Named but unparseable: versioning answers it with its own error, never from the cache.
                return false;
            }
        }
        catch (AmbiguousApiVersionException)
        {
            return false;
        }

        version ??= services.GetService<IOptions<ApiVersioningOptions>>()?.Value.DefaultApiVersion ?? ApiVersion.Default;
        versionKey = NormalizeApiVersion(version);
        return true;
    }

    /// <summary>
    /// One spelling per version: the group date, the major and minor numbers (a missing minor is 0, so
    /// <c>1</c> and <c>1.0</c> agree) and the status.
    /// </summary>
    private static string NormalizeApiVersion(ApiVersion version) =>
        string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{version.GroupVersion:yyyy-MM-dd}|{version.MajorVersion ?? 0}.{version.MinorVersion ?? 0}|{version.Status}");

    private static bool IsCacheableRequest(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);

    // SECURITY: the wide role read, not ClaimsPrincipal.IsInRole. IsInRole only matches the
    // identity's own role claim type, so against an identity provider that emits bare "role"/"roles"
    // claims the permission handler would grant the elevated payload while this check missed the
    // bypass, and that response would be stored under the shared public key.
    private bool IsBypassedCaller(HttpContext httpContext)
    {
        var user = httpContext.User;
        if (Array.Exists(_bypassRoles, user.HasRole))
        {
            return true;
        }

        if (_bypassPermissions.Length == 0)
        {
            return false;
        }

        // The same evaluation the permission handler grants the elevated payload by, so a caller the
        // endpoint answers with that payload is never served from, or stored into, the shared entry.
        var registry = httpContext.RequestServices?.GetService<IPermissionRegistry>();
        return Array.Exists(_bypassPermissions, permission => user.HoldsPermission(registry, permission));
    }
}
