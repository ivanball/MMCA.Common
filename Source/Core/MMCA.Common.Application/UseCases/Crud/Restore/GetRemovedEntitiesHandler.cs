using System.Linq.Expressions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;

namespace MMCA.Common.Application.UseCases.Crud.Restore;

/// <summary>
/// Generic handler for <see cref="GetRemovedEntitiesQuery{TEntity, TEntityDTO, TIdentifierType}"/>:
/// one page of the soft-deleted ("removed") rows of an aggregate, newest removal first, each mapped
/// with the aggregate's own DTO mapper and returned with when it was removed and by whom.
/// </summary>
/// <remarks>
/// <para>
/// The read lifts the <c>SoftDelete</c> query filter and only that one, so the <c>Tenant</c> filter
/// stays in force, and it is narrowed by the scope of a registered <c>IEntityScopeProvider</c>. The
/// two limits stated on <see cref="RestoreEntityHandler{TEntity, TIdentifierType}"/> apply here as
/// well: a scope declared only on the aggregate's own controller is not seen, and a scope predicate
/// that reads other soft-deletable rows must test <c>IsDeleted</c> on them itself.
/// </para>
/// <para>
/// Rows are ordered by removal time descending, then by id descending. A row removed before the
/// framework stamped removals has no removal time; where such rows sort is the database engine's
/// decision for null values (PostgreSQL puts them first in a descending order, SQL Server and
/// SQLite last).
/// </para>
/// <para>
/// Registered per aggregate by <c>AddEntityRestore</c>, beside
/// <see cref="RestoreEntityHandler{TEntity, TIdentifierType}"/>.
/// </para>
/// </remarks>
/// <typeparam name="TEntity">The aggregate root whose removed rows are read.</typeparam>
/// <typeparam name="TEntityDTO">The DTO each removed row is mapped to.</typeparam>
/// <typeparam name="TIdentifierType">The aggregate's primary key type.</typeparam>
/// <param name="unitOfWork">The ambient unit of work, source of the read repository and the caller's scope.</param>
/// <param name="mapper">The aggregate's own DTO mapper.</param>
public sealed class GetRemovedEntitiesHandler<TEntity, TEntityDTO, TIdentifierType>(
    IUnitOfWork unitOfWork,
    IEntityDTOMapper<TEntity, TEntityDTO, TIdentifierType> mapper)
    : IQueryHandler<
        GetRemovedEntitiesQuery<TEntity, TEntityDTO, TIdentifierType>,
        Result<PagedCollectionResult<RemovedEntityDTO<TEntityDTO>>>>
    where TEntity : AuditableAggregateRootEntity<TIdentifierType>
    where TEntityDTO : IBaseDTO<TIdentifierType>
    where TIdentifierType : notnull
{
    /// <summary>
    /// The largest page one call returns, the same cap the audit history read applies to its own
    /// paged read.
    /// </summary>
    public const int MaxPageSize = 500;

    /// <inheritdoc />
    public async Task<Result<PagedCollectionResult<RemovedEntityDTO<TEntityDTO>>>> HandleAsync(
        GetRemovedEntitiesQuery<TEntity, TEntityDTO, TIdentifierType> query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var page = Math.Max(query.Page, 1);
        var pageSize = Math.Clamp(query.PageSize, 1, MaxPageSize);

        // Computed in long: (page - 1) * pageSize overflows int for a large page number. An offset
        // past int.MaxValue is held there, which no table reaches, so the page comes back empty.
        var skip = (int)Math.Min((long)(page - 1) * pageSize, int.MaxValue);

        var scope = await EntityScope.GetAsync<TEntity, TIdentifierType>(unitOfWork, cancellationToken).ConfigureAwait(false);
        var specification = new RemovedPage(RemovedIn(scope), skip, pageSize);

        var repository = unitOfWork.GetReadRepository<TEntity, TIdentifierType>();
        var total = await repository.CountAsync(specification, cancellationToken).ConfigureAwait(false);
        var rows = await repository.ListAsync(specification, cancellationToken).ConfigureAwait(false);

        List<RemovedEntityDTO<TEntityDTO>> items =
        [
            .. rows.Select(entity => new RemovedEntityDTO<TEntityDTO>
            {
                Item = mapper.MapToDTO(entity),
                DeletedOn = entity.DeletedOn,
                DeletedBy = entity.DeletedBy,
            }),
        ];

        return Result.Success(new PagedCollectionResult<RemovedEntityDTO<TEntityDTO>>(
            items,
            new PaginationMetadata(total, pageSize, page)));
    }

    /// <summary>The predicate "removed, and inside the caller's scope when there is one".</summary>
    private static Expression<Func<TEntity, bool>> RemovedIn(Specification<TEntity, TIdentifierType>? scope)
    {
        Expression<Func<TEntity, bool>> removed = entity => entity.IsDeleted;

        return scope is null
            ? removed
            : new AndSpecification<TEntity, TIdentifierType>(
                new InlineSpecification<TEntity, TIdentifierType>(removed),
                new InlineSpecification<TEntity, TIdentifierType>(scope.Criteria)).Criteria;
    }

    /// <summary>
    /// The whole read as one specification, so the count and the page are taken through the same
    /// criteria and the same soft-delete scope (the count ignores the ordering and the paging).
    /// </summary>
    private sealed class RemovedPage : QuerySpecification<TEntity, TIdentifierType>
    {
        public RemovedPage(Expression<Func<TEntity, bool>> criteria, int skip, int take)
        {
            Criteria = criteria;

            WithSoftDeleted();
            AddOrderBy(entity => entity.DeletedOn, descending: true);
            AddOrderBy(entity => entity.Id, descending: true);
            ApplyPaging(skip, take);
        }

        public override Expression<Func<TEntity, bool>> Criteria { get; }
    }
}
