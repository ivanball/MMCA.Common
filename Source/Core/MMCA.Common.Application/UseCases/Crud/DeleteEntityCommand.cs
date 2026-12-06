using MMCA.Common.Application.UseCases.Markers;

namespace MMCA.Common.Application.UseCases.Crud;

/// <summary>
/// Generic delete command for any aggregate root entity. The <typeparamref name="TEntity"/>
/// type parameter distinguishes delete handlers for different entity types that share the same
/// identifier type, and supplies the default cache prefix that, when the host opts into query
/// caching, is evicted after a successful delete and also when the handler throws.
/// </summary>
/// <typeparam name="TEntity">The entity type to delete.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
/// <param name="Id">The primary key of the entity to delete.</param>
public sealed record DeleteEntityCommand<TEntity, TIdentifierType>(TIdentifierType Id) : ICacheInvalidating
    where TIdentifierType : notnull
{
    /// <summary>
    /// Gets the cache key prefix evicted (when the host opts into query caching) after a successful
    /// delete or a throwing handler; a failure result evicts nothing. Defaults to the
    /// aggregate-prefix convention every consumer already keys its cached reads under
    /// (<c>{entity full name}:</c>), because the generic controller constructs this command
    /// itself and cannot supply one. Set it to an empty string to opt out of invalidation.
    /// </summary>
    public string CachePrefix { get; init; } = EntityCachePrefix.For<TEntity>();
}
