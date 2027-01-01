using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.API.Idempotency;

/// <content>The key a request's stored answer is kept under.</content>
public sealed partial class IdempotencyFilter
{
    private static string CacheKeyPrefix => "idempotency:";

    /// <summary>
    /// Derives the cache key from the caller's identity, the HTTP method, the route template and
    /// the client-supplied key, hashed so the key length stays bounded regardless of what the
    /// client sends. Scoping to the caller stops one user's cached response from being replayed to
    /// another; scoping to method plus route stops the same key from colliding across endpoints
    /// (which, with services sharing one cache instance, would otherwise reach across services).
    /// </summary>
    private static string BuildCacheKey(ActionExecutingContext context, string idempotencyKey)
    {
        var subject = context.HttpContext.User.FindUserIdValue()
            ?? string.Concat("anon:", context.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");

        var route = context.ActionDescriptor.AttributeRouteInfo?.Template
            ?? context.HttpContext.Request.Path.Value
            ?? string.Empty;

        // \n is not valid in any component, so it cannot be used to forge a different tuple.
        var material = string.Join('\n', subject, context.HttpContext.Request.Method, route, idempotencyKey);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));

        return TenantCacheKey.Scope(
            context.HttpContext.RequestServices.GetService<ITenantContext>(),
            string.Concat(CacheKeyPrefix, Convert.ToHexStringLower(hash)));
    }
}
