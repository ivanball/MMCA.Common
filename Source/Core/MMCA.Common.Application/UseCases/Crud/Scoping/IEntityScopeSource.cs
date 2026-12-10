using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Specifications;

namespace MMCA.Common.Application.UseCases.Crud.Scoping;

/// <summary>
/// Resolves the registered <see cref="IEntityScopeProvider{TEntity, TIdentifierType}"/> for a write
/// handler. The framework's unit of work implements it, so the handler bases reach the scope
/// through the <see cref="Interfaces.Infrastructure.Persistence.IUnitOfWork"/> they already take,
/// and no derived handler needs a new constructor argument. A unit of work that does not implement
/// it (a test double) scopes nothing.
/// </summary>
public interface IEntityScopeSource
{
    /// <summary>
    /// Gets the current caller's scope for <typeparamref name="TEntity"/>, or
    /// <see langword="null"/> when no provider is registered or the provider leaves the caller
    /// unscoped. Costs no query when no provider is registered.
    /// </summary>
    /// <typeparam name="TEntity">The entity type about to be written.</typeparam>
    /// <typeparam name="TIdentifierType">The entity's identifier type.</typeparam>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The scope, or <see langword="null"/>.</returns>
    ValueTask<Specification<TEntity, TIdentifierType>?> GetScopeAsync<TEntity, TIdentifierType>(CancellationToken cancellationToken)
        where TEntity : AuditableBaseEntity<TIdentifierType>
        where TIdentifierType : notnull;
}
