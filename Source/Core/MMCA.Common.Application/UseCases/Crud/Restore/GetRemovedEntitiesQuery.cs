using System.Diagnostics.CodeAnalysis;
using MMCA.Common.Domain.Entities;

namespace MMCA.Common.Application.UseCases.Crud.Restore;

/// <summary>
/// Generic query for one page of the soft-deleted ("removed") rows of an aggregate, newest removal
/// first, so an operator can find the row to restore with
/// <see cref="RestoreEntityCommand{TEntity, TIdentifierType}"/>. The type parameters only
/// distinguish the handler of one aggregate from another's.
/// </summary>
/// <typeparam name="TEntity">The aggregate root whose removed rows are read.</typeparam>
/// <typeparam name="TEntityDTO">The DTO each removed row is mapped to.</typeparam>
/// <typeparam name="TIdentifierType">The aggregate's primary key type.</typeparam>
/// <param name="Page">The 1-based page number; values below 1 are treated as 1.</param>
/// <param name="PageSize">The page size, clamped to 1..500.</param>
[SuppressMessage(
    "Major Code Smell",
    "S2326:Unused type parameters should be removed",
    Justification = "TEntity and TEntityDTO are phantom type parameters by design: the query carries no entity data, and the closed generic type is what routes it to the handler of one aggregate (the container resolves IQueryHandler<GetRemovedEntitiesQuery<TEntity, TEntityDTO, TIdentifierType>, ...>).")]
public sealed record GetRemovedEntitiesQuery<TEntity, TEntityDTO, TIdentifierType>(int Page = 1, int PageSize = 50)
    where TEntity : AuditableAggregateRootEntity<TIdentifierType>
    where TIdentifierType : notnull;
