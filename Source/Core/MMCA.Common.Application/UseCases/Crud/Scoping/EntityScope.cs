using System.Linq.Expressions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Specifications;

namespace MMCA.Common.Application.UseCases.Crud.Scoping;

/// <summary>
/// Loads a write target inside the caller's scope in one query (STRIDE-E-003). The built-in
/// update, delete and child-entity handlers load through it; a derived handler that overrides
/// <c>LoadAsync</c> calls <see cref="LoadAsync{TEntity, TIdentifierType}"/> (or
/// <see cref="GetAsync{TEntity, TIdentifierType}"/> plus <see cref="ById{TEntity, TIdentifierType}"/>)
/// to keep the scope.
/// </summary>
public static class EntityScope
{
    /// <summary>
    /// Gets the caller's scope for <typeparamref name="TEntity"/> from the unit of work, or
    /// <see langword="null"/> when there is none (no provider registered, an unscoped caller, or a
    /// unit of work that is not an <see cref="IEntityScopeSource"/>).
    /// </summary>
    /// <typeparam name="TEntity">The entity type about to be written.</typeparam>
    /// <typeparam name="TIdentifierType">The entity's identifier type.</typeparam>
    /// <param name="unitOfWork">The handler's unit of work.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The scope, or <see langword="null"/>.</returns>
    public static ValueTask<Specification<TEntity, TIdentifierType>?> GetAsync<TEntity, TIdentifierType>(
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken)
        where TEntity : AuditableBaseEntity<TIdentifierType>
        where TIdentifierType : notnull =>
        unitOfWork is IEntityScopeSource source
            ? source.GetScopeAsync<TEntity, TIdentifierType>(cancellationToken)
            : ValueTask.FromResult<Specification<TEntity, TIdentifierType>?>(null);

    /// <summary>
    /// The predicate "this id, inside this scope". Only the scope's <c>Criteria</c> is used, so a
    /// shaped specification (includes, ordering, paging) composes too.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <typeparam name="TIdentifierType">The entity's identifier type.</typeparam>
    /// <param name="scope">The caller's scope.</param>
    /// <param name="id">The target's identifier.</param>
    /// <returns>A predicate matching the target only when the scope admits it.</returns>
    public static Expression<Func<TEntity, bool>> ById<TEntity, TIdentifierType>(
        Specification<TEntity, TIdentifierType> scope,
        TIdentifierType id)
        where TEntity : AuditableBaseEntity<TIdentifierType>
        where TIdentifierType : notnull
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(id);

        return new AndSpecification<TEntity, TIdentifierType>(
            new InlineSpecification<TEntity, TIdentifierType>(e => e.Id.Equals(id)),
            new InlineSpecification<TEntity, TIdentifierType>(scope.Criteria)).Criteria;
    }

    /// <summary>
    /// Loads the write target by id, filtered by the caller's scope in the same query. With no
    /// scope it runs <paramref name="unscopedLoad"/>, the handler's own load, unchanged.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <typeparam name="TIdentifierType">The entity's identifier type.</typeparam>
    /// <param name="unitOfWork">The handler's unit of work.</param>
    /// <param name="repository">The entity's repository.</param>
    /// <param name="id">The target's identifier.</param>
    /// <param name="includes">Navigations to eager-load.</param>
    /// <param name="asTracking">Whether to track the loaded entity.</param>
    /// <param name="unscopedLoad">The load to run when the caller is unscoped.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The entity, or <see langword="null"/> when it is missing or outside the scope.</returns>
    public static async Task<TEntity?> LoadAsync<TEntity, TIdentifierType>(
        IUnitOfWork unitOfWork,
        IRepository<TEntity, TIdentifierType> repository,
        TIdentifierType id,
        IEnumerable<string> includes,
        bool asTracking,
        Func<Task<TEntity?>> unscopedLoad,
        CancellationToken cancellationToken)
        where TEntity : AuditableAggregateRootEntity<TIdentifierType>
        where TIdentifierType : notnull
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(unscopedLoad);

        var scope = await GetAsync<TEntity, TIdentifierType>(unitOfWork, cancellationToken).ConfigureAwait(false);
        if (scope is null)
            return await unscopedLoad().ConfigureAwait(false);

        return await repository.FirstOrDefaultAsync(
            ById(scope, id),
            includes,
            asTracking,
            ignoreQueryFilters: false,
            cancellationToken).ConfigureAwait(false);
    }
}
