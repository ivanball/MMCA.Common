using MMCA.Common.Application.UseCases.Markers;

namespace MMCA.Common.Application.UseCases.Crud.Restore;

/// <summary>
/// Generic restore command for any aggregate root that publishes
/// <see cref="Domain.Interfaces.IReactivatable"/>: brings one soft-deleted ("removed") row back into
/// the active set. The counterpart of <see cref="DeleteEntityCommand{TEntity, TIdentifierType}"/>,
/// with the same cache eviction: when the host opts into query caching, the aggregate's cached reads
/// (the <c>{entity full name}:</c> key space, through the entity-keyed marker) are evicted after a
/// successful restore and also when the handler throws; a failure result evicts nothing.
/// </summary>
/// <typeparam name="TEntity">The entity type to restore.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
/// <param name="Id">The primary key of the removed entity to restore.</param>
public sealed record RestoreEntityCommand<TEntity, TIdentifierType>(TIdentifierType Id) : ICacheInvalidating<TEntity>
    where TIdentifierType : notnull;
