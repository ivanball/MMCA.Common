using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.API.Middleware;

/// <summary>
/// Middleware that validates authenticated users have not been soft-deleted or locked (BR-133).
/// If <c>User.IsDeleted = true</c> for the authenticated user's ID, the request is rejected with HTTP 401.
/// The marker in <see cref="SoftDeletedUserCache"/> means "deleted or locked" (an erasure, an
/// administrator's lock or a machine-client revocation writes it; an unlock clears it). It is honored on
/// every host and is read from the shared store (never a replica's local copy), so a delete, lock or
/// unlock handled on one replica is seen by all of them at once. A host that registers an
/// <see cref="ISoftDeletedUserValidator"/> (the Identity host) also falls back to that query when no
/// marker is set, and writes the marker when the query finds the user deleted; the query checks
/// deletion only, so a lock is enforced here by the marker alone (and, once it expires, by the sign-in
/// and refresh gates, which refuse a locked account a new token). A "not deleted" answer is never cached, since a replica's local copy of it
/// would outlive a delete made elsewhere; the cost is one shared-store read and one query per
/// authenticated request on that host.
/// </summary>
/// <param name="next">The next middleware in the pipeline.</param>
/// <remarks>
/// <para>
/// This check fails OPEN: if the cache or the validator query throws, the failure is logged and
/// the request proceeds instead of being rejected. That is a deliberate security trade-off.
/// </para>
/// <para>
/// Failing closed would convert any cache or database blip into a complete outage for every
/// authenticated request across the application, since this middleware runs on the hot path of
/// all of them. The exposure it buys back is bounded: access tokens live
/// <c>Jwt:AccessTokenExpirationMinutes</c> (15 by default), so a deleted or locked user's token is
/// dead within that lifetime plus the bearer clock skew regardless of what this middleware decides, and
/// the deletion or lock itself already revoked the refresh token, so no new access token can be minted.
/// The residual risk is therefore a deleted or locked user continuing to be served for at most the remaining
/// lifetime of one already-issued access token, and only while the cache or database is unhealthy.
/// </para>
/// </remarks>
public sealed partial class SoftDeletedUserMiddleware(RequestDelegate next)
{
    private static readonly string DefaultTenantClaimType = new TenancySettings().ClaimType;

    /// <summary>
    /// Checks if the authenticated user has been soft-deleted and rejects the request if so.
    /// </summary>
    /// <param name="context">The HTTP context for the current request.</param>
    /// <param name="currentUserService">Service to access the current user's identity.</param>
    /// <param name="cacheService">Cache service for caching deleted user lookups.</param>
    /// <param name="logger">Logger used to report cache or validator failures that were failed open.</param>
    /// <returns>A task representing the middleware execution.</returns>
    /// <remarks>
    /// <para>
    /// <see cref="ISoftDeletedUserValidator"/> is resolved lazily via
    /// <see cref="IServiceProvider.GetService(Type)"/> instead of being declared as an
    /// InvokeAsync parameter. The validator is implemented by the Identity module; in
    /// extracted services that do not host Identity (e.g., the Catalog microservice),
    /// no implementation is registered. Resolving lazily means the middleware no-ops
    /// in those services for unauthenticated requests instead of 500-ing every request before any
    /// downstream gRPC/REST endpoint runs. Such a service still reads the deleted-user marker for an
    /// authenticated request and answers 401 when it is set; a cache miss or a cache failure passes
    /// the request through.
    /// </para>
    /// <para>
    /// The logger is an InvokeAsync parameter (per-invoke injection) rather than a constructor
    /// parameter, matching how this convention-based middleware already takes its other services.
    /// </para>
    /// </remarks>
    public async Task InvokeAsync(
        HttpContext context,
        ICurrentUserService currentUserService,
        ICacheService cacheService,
        ILogger<SoftDeletedUserMiddleware> logger)
    {
        ArgumentNullException.ThrowIfNull(context);

        var userId = currentUserService.UserId;
        if (userId is null)
        {
            // Unauthenticated request, pass through. This is the common path in extracted
            // services that don't host Identity: they receive only internal gRPC/HTTP traffic
            // without an authenticated user, so the middleware never needs the validator.
            await next(context).ConfigureAwait(false);
            return;
        }

        var (isMarked, cacheReachable) = await ReadMarkerAsync(context, userId.Value, cacheService, logger).ConfigureAwait(false);
        if (isMarked)
        {
            // The marker is honored on every host, including one that does not host Identity: the
            // module that deleted or locked the user wrote it to the shared cache, and it outlives any
            // access token issued before the delete or lock (see SoftDeletedUserCache.MarkerDuration).
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var softDeletedUserValidator = context.RequestServices.GetService<ISoftDeletedUserValidator>();
        if (softDeletedUserValidator is null)
        {
            // No validator registered: this service does not host Identity, so a cache miss (or an
            // unreachable cache) has nothing to fall back to. Fail open: Identity is the source of
            // truth, and the marker check above already caught a user it deleted.
            await next(context).ConfigureAwait(false);
            return;
        }

        // No marker (or an unreachable cache): check the database. A "not deleted" answer is never
        // cached: every replica keeps its own local copy of a cached value, so a cached live answer
        // would outlive a delete made on another replica.
        bool isDeleted;
        try
        {
            isDeleted = await softDeletedUserValidator
                .IsUserSoftDeletedAsync(userId.Value, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Both lookups are unavailable, so there is no evidence either way. Proceed
            // (see the fail-open rationale on the class), bounded by access-token lifetime.
            LogValidatorFailed(logger, userId.Value, ex);
            await next(context).ConfigureAwait(false);
            return;
        }

        if (isDeleted)
        {
            if (cacheReachable)
            {
                // The database just read is the one of this scope's tenant when it has its own.
                var cacheKey = SoftDeletedUserCache.KeyFor(
                    userId.Value, context.RequestServices.GetService<IAccountDatabaseTenant>()?.TenantId);
                try
                {
                    // The deleted-user marker must outlive the access token.
                    await cacheService
                        .SetAsync(cacheKey, true, MarkerDurationFor(context.RequestServices), context.RequestAborted)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The authoritative answer is already in hand, so a failed cache write only
                    // costs the next request another database lookup.
                    LogCacheWriteFailed(logger, cacheKey, ex);
                }
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    private static async Task<(bool IsMarked, bool CacheReachable)> ReadMarkerAsync(
        HttpContext context,
        UserIdentifierType userId,
        ICacheService cacheService,
        ILogger logger)
    {
        var cacheReachable = true;
        foreach (var cacheKey in MarkerKeys(context, userId))
        {
            try
            {
                // Read from the shared store, never from this replica's L1 copy: the marker is written by
                // whichever replica handled the delete, and a local read could miss it for up to the
                // local cache duration.
                if (await cacheService.GetFromSharedStoreAsync<bool?>(cacheKey, context.RequestAborted).ConfigureAwait(false) is true)
                {
                    return (true, cacheReachable);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fail open onto the validator query (when this host has one): a cache outage must not
                // take down every authenticated request. The write is skipped too, since the same store
                // is down.
                LogCacheReadFailed(logger, cacheKey, ex);
                cacheReachable = false;
            }
        }

        return (false, cacheReachable);
    }

    /// <summary>
    /// The markers that can name this token's account. A token that says its account is in a tenant's own
    /// database (<see cref="AuthClaimTypes.AccountTenant"/>) has that one only: the marker without a tenant
    /// is about another person with the same id. A token that does not say so is checked against the
    /// marker without a tenant and, when its tenant is known, that tenant's too. The second covers a token
    /// issued before the claim existed or minted by the app itself; without it a deleted user would pass.
    /// </summary>
    private static string[] MarkerKeys(HttpContext context, UserIdentifierType userId)
    {
        if (ClaimValue(context, AuthClaimTypes.AccountTenant) is { } owner)
        {
            return [SoftDeletedUserCache.KeyFor(userId, owner)];
        }

        // The claim first: it is signed with the user id, and a service that does not resolve tenants
        // still receives it.
        var claimType = context.RequestServices.GetService<IOptions<TenancySettings>>()?.Value.ClaimType ?? DefaultTenantClaimType;
        var tenantId = ClaimValue(context, claimType) ?? context.RequestServices.GetService<ITenantContext>()?.TenantId;
        return tenantId is null
            ? [SoftDeletedUserCache.KeyFor(userId)]
            : [SoftDeletedUserCache.KeyFor(userId), SoftDeletedUserCache.KeyFor(userId, tenantId)];
    }

    private static string? ClaimValue(HttpContext context, string claimType) =>
        context.User.FindFirst(claimType)?.Value is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    /// <summary>
    /// The marker lifetime on this host: the access-token lifetime plus the bearer clock skew, never
    /// less than <see cref="SoftDeletedUserCache.MarkerDuration"/>. With no <see cref="ITokenService"/>
    /// registered the lifetime is unknown here, so the default duration is written.
    /// </summary>
    private static TimeSpan MarkerDurationFor(IServiceProvider? services) =>
        services?.GetService<ITokenService>() is { } tokens
            ? SoftDeletedUserCache.MarkerDurationFor(tokens.AccessTokenLifetime, ViewAsEndedMarker.ClockSkew(services))
            : SoftDeletedUserCache.MarkerDuration;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Soft-deleted user cache read failed for key '{CacheKey}'; falling back to the validator query when one is registered")]
    private static partial void LogCacheReadFailed(
        ILogger logger,
        string cacheKey,
        Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Soft-deleted user cache write failed for key '{CacheKey}'; the request proceeds uncached")]
    private static partial void LogCacheWriteFailed(
        ILogger logger,
        string cacheKey,
        Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Soft-deleted user validation failed for user '{UserId}'; the request is allowed through (fail open)")]
    private static partial void LogValidatorFailed(
        ILogger logger,
        UserIdentifierType userId,
        Exception exception);
}
