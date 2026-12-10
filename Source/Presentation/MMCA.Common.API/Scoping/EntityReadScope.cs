using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Specifications;

namespace MMCA.Common.API.Scoping;

/// <summary>
/// The controller side of <see cref="IEntityScopeProvider{TEntity, TIdentifierType}"/>
/// (STRIDE-E-003): the read endpoints filter by the same registered scope the write handlers apply
/// in their load.
/// </summary>
internal static class EntityReadScope
{
    /// <summary>
    /// Whether a scope provider is registered for <typeparamref name="TEntity"/>, in which case the
    /// built-in write handlers apply the scope themselves and a controller pre-check would only
    /// repeat the query.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <typeparam name="TIdentifierType">The entity's identifier type.</typeparam>
    /// <param name="httpContext">The current request.</param>
    /// <returns><see langword="true"/> when a provider is registered.</returns>
    public static bool HandlersApplyScope<TEntity, TIdentifierType>(HttpContext? httpContext)
        where TEntity : AuditableBaseEntity<TIdentifierType>
        where TIdentifierType : notnull =>
        httpContext?.RequestServices?.GetService<IEntityScopeProvider<TEntity, TIdentifierType>>() is not null;

    /// <summary>
    /// The registered provider's scope, or <paramref name="fallback"/> (the controller's
    /// synchronous export hook) when no provider is registered.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <typeparam name="TIdentifierType">The entity's identifier type.</typeparam>
    /// <param name="httpContext">The current request.</param>
    /// <param name="fallback">The controller's own scope, used when no provider is registered.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The scope, or <see langword="null"/> for an unscoped read.</returns>
    public static ValueTask<Specification<TEntity, TIdentifierType>?> ForAsync<TEntity, TIdentifierType>(
        HttpContext? httpContext,
        Func<Specification<TEntity, TIdentifierType>?> fallback,
        CancellationToken cancellationToken)
        where TEntity : AuditableBaseEntity<TIdentifierType>
        where TIdentifierType : notnull =>
        httpContext?.RequestServices?.GetService<IEntityScopeProvider<TEntity, TIdentifierType>>() is { } provider
            ? provider.GetScopeAsync(cancellationToken)
            : ValueTask.FromResult(fallback());
}
