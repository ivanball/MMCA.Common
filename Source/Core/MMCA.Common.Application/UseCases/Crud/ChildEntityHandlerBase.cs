using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.UseCases.Crud;

/// <summary>
/// The shared add-a-child-to-an-aggregate workflow: load the parent aggregate tracked and with its
/// child collection included, fail with <c>NotFound</c> when it is gone, delegate to the aggregate
/// method that owns the invariant, save only on success, and answer with the new child's DTO.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Includes"/> is <b>abstract on purpose</b>. Loading the child collection is what makes
/// the aggregate's duplicate check meaningful, so naming it has to be a deliberate act rather than an
/// inherited default; an add whose aggregate genuinely reads no existing child returns an empty list
/// and says so.
/// </para>
/// <para>
/// The child is mapped through <see cref="MapChild"/> rather than an injected
/// <c>IEntityDTOMapper</c>, because the DTO belongs to the CHILD entity, whose identifier type is
/// usually not the parent's. Implement it as a one-line call into the module's own child mapper.
/// </para>
/// <para>
/// Two identical adds that arrive together both pass the aggregate's duplicate check, because each
/// loaded the parent before the other saved, and the unique index rejects the second insert. When the
/// unit of work classifies that failure as a unique-constraint violation (the framework's unit of work
/// does, through the host's <see cref="IUniqueConstraintViolationDetector"/>), the handler re-reads the
/// parent untracked, so the read reflects only what is stored and not this request's pending add, and
/// runs <see cref="Apply"/> once more on that copy. When the concurrent request saved the same child,
/// the aggregate answers with exactly the duplicate error a sequential second add gets, in place of the
/// generic data-conflict 409. Any other unique violation (a key collision, another index) leaves the
/// stored aggregate accepting the add, and the original exception propagates unchanged, as it does for
/// an aggregate whose add has no duplicate rule.
/// </para>
/// </remarks>
/// <typeparam name="TCommand">The command type.</typeparam>
/// <typeparam name="TParent">The parent aggregate root.</typeparam>
/// <typeparam name="TIdentifierType">The parent aggregate's primary key type.</typeparam>
/// <typeparam name="TChild">The child entity the aggregate method returns.</typeparam>
/// <typeparam name="TChildDTO">The DTO returned on success.</typeparam>
public abstract class AddChildEntityHandlerBase<TCommand, TParent, TIdentifierType, TChild, TChildDTO>(
    IUnitOfWork unitOfWork)
    : ICommandHandler<TCommand, Result<TChildDTO>>
    where TParent : AuditableAggregateRootEntity<TIdentifierType>
    where TIdentifierType : notnull
{
    /// <summary>The ambient unit of work (exposed so an override can reach another repository).</summary>
    protected IUnitOfWork UnitOfWork => unitOfWork;

    /// <summary>
    /// The name reported as the <c>Source</c> of a <c>NotFound</c> failure. Defaults to the concrete
    /// handler's own type name, which is what every hand-written copy passed.
    /// </summary>
    protected virtual string HandlerName => GetType().Name;

    /// <summary>
    /// Whether the parent aggregate is loaded with change tracking. <see langword="true"/> by
    /// default: a no-tracking load would turn the add into a silent no-op.
    /// </summary>
    protected virtual bool AsTracking => true;

    /// <summary>
    /// The child collection to eager-load with the parent. See the type remarks: this is abstract so
    /// that naming (or deliberately not naming) the join collection is an explicit decision.
    /// </summary>
    protected abstract IEnumerable<string> Includes { get; }

    /// <summary>Extracts the parent aggregate's primary key from the command.</summary>
    /// <param name="command">The command being handled.</param>
    /// <returns>The primary key to load.</returns>
    protected abstract TIdentifierType ParentId(TCommand command);

    /// <summary>
    /// Calls the aggregate method that adds the child and owns the invariant (uniqueness, capacity,
    /// state). A failure short-circuits before the save.
    /// </summary>
    /// <param name="parent">The loaded, tracked parent aggregate.</param>
    /// <param name="command">The command being handled.</param>
    /// <returns>The newly added child, or the refused invariant.</returns>
    protected abstract Result<TChild> Apply(TParent parent, TCommand command);

    /// <summary>Maps the newly added child to the DTO the handler answers with.</summary>
    /// <param name="child">The child returned by <see cref="Apply"/>.</param>
    /// <returns>The child's DTO.</returns>
    protected abstract TChildDTO MapChild(TChild child);

    /// <summary>
    /// Structured-logging hook, called after a successful save. The default does nothing; override it
    /// with a call to the module's own <c>[LoggerMessage]</c> partial.
    /// </summary>
    /// <param name="parent">The parent aggregate.</param>
    /// <param name="child">The newly added child.</param>
    /// <param name="command">The command that was handled.</param>
    protected virtual void LogAdded(TParent parent, TChild child, TCommand command)
    {
        // No-op by design: logging is per-module vocabulary, so the base only provides the call site.
    }

    /// <summary>
    /// Post-save hook, called after <see cref="LogAdded"/> and before the DTO is mapped. The default
    /// does nothing.
    /// <para>
    /// Runs after the save. For a command that is not <c>ITransactional</c> that save is the commit, so
    /// an exception here reports an already-committed write as failed and the client's retry re-runs a
    /// write that landed. For an <c>ITransactional</c> command the transaction decorator commits only
    /// after the handler returns, so the hook runs BEFORE the commit: an exception rolls the write back,
    /// and any side effect the hook already performed stands for a write that never committed; defer
    /// such work past the commit (an internal command or an integration event) instead. Either way the
    /// base has no logger and does not guard the call, so an override that does I/O must catch and log
    /// its own failures.
    /// </para>
    /// </summary>
    /// <param name="parent">The parent aggregate.</param>
    /// <param name="child">The newly added child.</param>
    /// <param name="command">The command that was handled.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    protected virtual Task OnAddedAsync(TParent parent, TChild child, TCommand command, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <inheritdoc />
    public virtual async Task<Result<TChildDTO>> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        var repository = unitOfWork.GetRepository<TParent, TIdentifierType>();

        // The join collection has to be loaded, or the aggregate's duplicate check runs against an
        // empty in-memory list and the double-submit surfaces as a raw unique-index 409.
        // Filtered by the caller's scope in the same query when one is registered (STRIDE-E-003).
        var parentId = ParentId(command);
        var parent = await EntityScope.LoadAsync(
                unitOfWork,
                repository,
                parentId,
                Includes,
                AsTracking,
                () => repository.GetByIdAsync(parentId, Includes, AsTracking, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);
        if (parent is null)
            return Result.Failure<TChildDTO>(Error.NotFound.For<TParent>(HandlerName));

        var result = Apply(parent, command);
        if (!result.TryGetValue(out var child))
            return Result.Failure<TChildDTO>(result.Errors);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (unitOfWork is IUniqueConstraintViolationDetector detector
            && detector.IsUniqueConstraintViolation(exception))
        {
            // Possibly lost the insert race to a concurrent identical add (see the type remarks). The
            // tracked parent already holds this request's own pending child, so the add is re-run on a
            // fresh, untracked read of the stored aggregate instead: only a child that another request
            // actually saved makes it refuse. Nothing re-run here is tracked or saved.
            var stored = await repository
                .GetByIdAsync(ParentId(command), Includes, asTracking: false, cancellationToken)
                .ConfigureAwait(false);
            if (stored is null)
                throw;

            var duplicate = Apply(stored, command);
            if (duplicate.IsSuccess)
                throw;

            return Result.Failure<TChildDTO>(duplicate.Errors);
        }

        LogAdded(parent, child, command);
        await OnAddedAsync(parent, child, command, cancellationToken).ConfigureAwait(false);

        return Result.Success(MapChild(child));
    }
}

/// <summary>
/// The shared remove-a-child-from-an-aggregate workflow: the load-mutate-save pipeline of
/// <see cref="MutateEntityHandlerBase{TCommand, TEntity, TIdentifierType}"/> with the child
/// collection made a required include, because a remove that cannot see the collection cannot find
/// the child and reports a wrong <c>NotFound</c>.
/// </summary>
/// <remarks>
/// Implement <c>MutateAsync</c> as a one-line call into the aggregate's remove method, wrapped with
/// <see cref="Task.FromResult{TResult}(TResult)"/>. A remove whose command can also arrive addressed
/// by the child's own id (with no parent id) overrides <c>LoadAsync</c> to resolve the owning root.
/// </remarks>
/// <typeparam name="TCommand">The command type.</typeparam>
/// <typeparam name="TParent">The parent aggregate root.</typeparam>
/// <typeparam name="TIdentifierType">The parent aggregate's primary key type.</typeparam>
public abstract class RemoveChildEntityHandlerBase<TCommand, TParent, TIdentifierType>(IUnitOfWork unitOfWork)
    : MutateEntityHandlerBase<TCommand, TParent, TIdentifierType>(unitOfWork)
    where TParent : AuditableAggregateRootEntity<TIdentifierType>
    where TIdentifierType : notnull
{
    /// <summary>
    /// The child collection to eager-load with the parent. Required here: the aggregate's remove
    /// method searches this collection.
    /// </summary>
    protected abstract override IEnumerable<string> Includes { get; }
}
