using System.Linq.Expressions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.UseCases.Crud.Restore;

/// <summary>
/// Generic restore handler for any aggregate root that publishes <see cref="IReactivatable"/>.
/// Loads the soft-deleted ("removed") row by id, invokes its <c>Reactivate()</c> (which may enforce
/// business rules and raise domain events), and persists the change if successful. The counterpart
/// of <see cref="DeleteEntityHandler{TEntity, TIdentifierType}"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Opt-in per aggregate, twice.</b> The <see cref="IReactivatable"/> constraint means an aggregate
/// that did not publish its own <c>Reactivate()</c> cannot be closed over this handler at all:
/// bringing a removed row back is a business decision each aggregate makes for itself (BR-135), not a
/// capability every soft-deletable row inherits. And the handler is registered only by an explicit
/// <c>AddEntityRestore</c> call, never by <c>AddEntityCrud</c>.
/// </para>
/// <para>
/// <b>The load lifts the soft-delete filter and nothing else.</b> A removed row is invisible behind
/// the <c>SoftDelete</c> query filter, so the load drops that one filter; the <c>Tenant</c> filter
/// stays in force, and the scope of a registered <c>IEntityScopeProvider</c> (STRIDE-E-003) is
/// applied in the same query, so a removed row outside that scope answers <c>NotFound</c> exactly
/// like a missing one.
/// </para>
/// <para>
/// <b>Two limits of that scope.</b> Only a provider's scope reaches this handler: a scope declared
/// by overriding a read hook on the aggregate's own controller is invisible here, so an aggregate
/// scoped that way must register the same rule as a provider before it is given a restore. And the
/// filter is lifted for the whole query, so a scope predicate that reads other soft-deletable rows
/// (a membership, an assignment, a parent reached through a navigation) sees their removed rows
/// too; such a predicate must test <c>IsDeleted</c> on those rows itself.
/// </para>
/// <para>
/// <b>Unique indexes cover active rows only.</b> While a row is removed, another row may take its
/// natural key (a name, a code, an email). Restoring the removed row then fails on the index when the
/// change is saved. Override <see cref="OnRestoringAsync"/> to refuse that case with the aggregate's
/// own error instead: the framework cannot know which properties form a natural key.
/// </para>
/// <para>
/// <b>No events are raised here.</b> Domain events belong to the aggregate's <c>Reactivate()</c>. In
/// a host that records the audit trail the restore needs no explicit entry either: the trail records
/// the <c>IsDeleted</c> change of an audited entity like any other property change.
/// </para>
/// <para>
/// Like the delete handler it is left unsealed, with its workflow split into overridable steps; a
/// consumer's subclass is a normal module handler and must be sealed and co-located like any other.
/// </para>
/// </remarks>
/// <typeparam name="TEntity">The aggregate root entity type.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
public class RestoreEntityHandler<TEntity, TIdentifierType>(
    IUnitOfWork unitOfWork)
    : ICommandHandler<RestoreEntityCommand<TEntity, TIdentifierType>, Result>
    where TEntity : AuditableAggregateRootEntity<TIdentifierType>, IReactivatable
    where TIdentifierType : notnull
{
    /// <summary>The ambient unit of work (exposed so an override can reach another repository).</summary>
    protected IUnitOfWork UnitOfWork => unitOfWork;

    /// <summary>
    /// The name reported as the <c>Source</c> of a <c>NotFound</c> failure. Defaults to the open
    /// handler name rather than the runtime <c>`2</c>-suffixed one, so the failure reads the same
    /// whichever subclass produced it.
    /// </summary>
    protected virtual string HandlerName => nameof(RestoreEntityHandler<,>);

    /// <summary>
    /// Navigation properties to eager-load with the aggregate. Empty by default. Override with the
    /// child collections the aggregate's <c>Reactivate()</c> brings back with it, or that a
    /// pre-restore invariant has to see.
    /// </summary>
    protected virtual IEnumerable<string> Includes => [];

    /// <inheritdoc />
    public virtual async Task<Result> HandleAsync(
        RestoreEntityCommand<TEntity, TIdentifierType> command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var repository = unitOfWork.GetRepository<TEntity, TIdentifierType>();
        var entity = await LoadAsync(repository, command, cancellationToken).ConfigureAwait(false);
        if (entity is null)
            return Result.Failure(Error.NotFound.For<TEntity>(HandlerName));

        var refusal = await OnRestoringAsync(entity, command, cancellationToken).ConfigureAwait(false);
        if (refusal.IsFailure)
            return refusal;

        var result = entity.Reactivate();
        if (result.IsSuccess)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            LogRestored(entity, command);
        }

        return result;
    }

    /// <summary>
    /// Loads the aggregate in one tracked query with the soft-delete filter lifted, inside the
    /// caller's entity scope when one is registered. An active row with this id is returned too: the
    /// aggregate's own <c>Reactivate()</c> is what refuses it, so the "not removed" failure carries
    /// the entity's vocabulary rather than reading as a missing row.
    /// </summary>
    /// <param name="repository">The aggregate's repository, already resolved from the unit of work.</param>
    /// <param name="command">The command being handled.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The aggregate, or <see langword="null"/> when it does not exist or is outside the scope.</returns>
    protected virtual async Task<TEntity?> LoadAsync(
        IRepository<TEntity, TIdentifierType> repository,
        RestoreEntityCommand<TEntity, TIdentifierType> command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(command);

        var id = command.Id;
        var includes = Includes as IReadOnlyCollection<string> ?? [.. Includes];

        // The shared EntityScope.LoadAsync reads behind the soft-delete filter, which is exactly the
        // row this handler is after, so the scoped predicate is composed here and the filter lifted.
        var scope = await EntityScope.GetAsync<TEntity, TIdentifierType>(unitOfWork, cancellationToken).ConfigureAwait(false);
        Expression<Func<TEntity, bool>> target = scope is null
            ? entity => entity.Id.Equals(id)
            : EntityScope.ById(scope, id);

        return await repository.FirstOrDefaultAsync(
            target,
            includes,
            asTracking: true,
            ignoreQueryFilters: true,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Pre-restore validation, run after the aggregate is loaded and before its <c>Reactivate()</c>
    /// is called. The default accepts. Override it with an invariant the aggregate itself cannot
    /// check because it spans more than the aggregate (an active row that took the removed row's
    /// name, a parent that was removed in the meantime); a failure returns to the caller unchanged,
    /// the row stays removed and nothing is saved.
    /// </summary>
    /// <param name="entity">The loaded, tracked aggregate.</param>
    /// <param name="command">The command being handled.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success to proceed with the restore, or the refusal that stops it.</returns>
    protected virtual Task<Result> OnRestoringAsync(
        TEntity entity,
        RestoreEntityCommand<TEntity, TIdentifierType> command,
        CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success());

    /// <summary>
    /// Structured-logging hook, called after a successful save. The default does nothing; override it
    /// with a call to the module's own <c>[LoggerMessage]</c> partial.
    /// </summary>
    /// <param name="entity">The restored aggregate.</param>
    /// <param name="command">The command that was handled.</param>
    protected virtual void LogRestored(TEntity entity, RestoreEntityCommand<TEntity, TIdentifierType> command)
    {
        // No-op by design: logging is per-module vocabulary, so the base only provides the call site.
    }
}
