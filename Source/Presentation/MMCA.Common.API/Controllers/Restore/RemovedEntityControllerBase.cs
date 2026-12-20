using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MMCA.Common.API.Idempotency;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud.Restore;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;

namespace MMCA.Common.API.Controllers.Restore;

/// <summary>
/// Base controller for the opt-in "removed rows" endpoints of one aggregate (ADR-005): a paged read
/// of its soft-deleted rows, newest removal first, and the restore of one of them.
/// </summary>
/// <remarks>
/// <para>
/// A derived controller supplies the route, the API version and the permission, and nothing else:
/// </para>
/// <code>
/// [Route("Products/Removed")]
/// [ApiVersion("1.0")]
/// [HasPermission("products:manage")]
/// public sealed class RemovedProductsController(
///     IQueryHandler&lt;GetRemovedEntitiesQuery&lt;Product, ProductDTO, ProductIdentifierType&gt;, Result&lt;PagedCollectionResult&lt;RemovedEntityDTO&lt;ProductDTO&gt;&gt;&gt;&gt; removedHandler,
///     ICommandHandler&lt;RestoreEntityCommand&lt;Product, ProductIdentifierType&gt;, Result&gt; restoreHandler)
///     : RemovedEntityControllerBase&lt;Product, ProductDTO, ProductIdentifierType&gt;(removedHandler, restoreHandler);
/// </code>
/// <para>
/// <b>Route contract.</b> <c>GET {prefix}?page={p}&amp;pageSize={s}</c> answers a
/// <see cref="PagedCollectionResult{T}"/> of <see cref="RemovedEntityDTO{TEntityDTO}"/>;
/// <c>POST {prefix}/{id}/restore</c> answers 204, a 404 for an id that is missing or outside the
/// caller's scope, and the aggregate's own refusal for a row that is not removed or that an
/// invariant refuses. The restore honors the <c>Idempotency-Key</c> header like every other
/// framework write that creates or revives a resource.
/// </para>
/// <para>
/// <b>Registration.</b> <c>AddEntityRestore&lt;TEntity, TEntityDTO, TIdentifierType&gt;()</c>
/// registers both handlers; the aggregate must publish <see cref="IReactivatable"/>.
/// </para>
/// <para>
/// <b>Authorization.</b> The permission is the application's vocabulary, so the derived controller
/// declares it. The class-level <see cref="AuthorizeAttribute"/> is the floor: a derived controller
/// that forgets its permission still refuses an anonymous caller, but admits every signed-in one, so
/// the permission attribute is not optional.
/// </para>
/// <para>
/// <b>Row scope.</b> This controller is separate from the aggregate's own controller and does not see
/// a row scope declared there by overriding <c>GetReadSpecificationAsync</c> or
/// <c>GetExportSpecification</c>. The handlers apply the scope of a registered
/// <c>IEntityScopeProvider</c> only; with none registered, every caller the permission admits reads
/// and restores every removed row of the tenant.
/// </para>
/// </remarks>
/// <typeparam name="TEntity">The aggregate root entity type.</typeparam>
/// <typeparam name="TEntityDTO">The DTO returned to clients.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
/// <param name="removedHandler">The removed-rows query handler.</param>
/// <param name="restoreHandler">The restore command handler.</param>
[Authorize]
public abstract class RemovedEntityControllerBase<TEntity, TEntityDTO, TIdentifierType>(
    IQueryHandler<
        GetRemovedEntitiesQuery<TEntity, TEntityDTO, TIdentifierType>,
        Result<PagedCollectionResult<RemovedEntityDTO<TEntityDTO>>>> removedHandler,
    ICommandHandler<RestoreEntityCommand<TEntity, TIdentifierType>, Result> restoreHandler)
    : ApiControllerBase
    where TEntity : AuditableAggregateRootEntity<TIdentifierType>, IReactivatable
    where TEntityDTO : IBaseDTO<TIdentifierType>
    where TIdentifierType : notnull
{
    /// <summary>
    /// Gets the removed-rows query handler, for a derived controller that overrides
    /// <see cref="GetRemovedAsync"/>.
    /// </summary>
    protected IQueryHandler<GetRemovedEntitiesQuery<TEntity, TEntityDTO, TIdentifierType>, Result<PagedCollectionResult<RemovedEntityDTO<TEntityDTO>>>> RemovedHandler { get; } =
        removedHandler;

    /// <summary>
    /// Gets the restore command handler, for a derived controller that overrides
    /// <see cref="RestoreAsync"/>.
    /// </summary>
    protected ICommandHandler<RestoreEntityCommand<TEntity, TIdentifierType>, Result> RestoreHandler { get; } = restoreHandler;

    /// <summary>
    /// Returns one page of the removed rows, newest removal first, each with when it was removed and
    /// by whom. Rows with no recorded removal time sort where the database engine puts null values.
    /// </summary>
    /// <param name="page">The 1-based page number.</param>
    /// <param name="pageSize">The page size, 1 to 500.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The page of removed rows, or a Problem Details refusal.</returns>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status403Forbidden, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<PagedCollectionResult<RemovedEntityDTO<TEntityDTO>>>> GetRemovedAsync(
        [Range(1, int.MaxValue)] int page = 1,
        [Range(1, 500)] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var result = await RemovedHandler
            .HandleAsync(new GetRemovedEntitiesQuery<TEntity, TEntityDTO, TIdentifierType>(page, pageSize), cancellationToken)
            .ConfigureAwait(false);

        return result.TryGetValue(out var removed)
            ? Ok(removed)
            : HandleFailure(result.Errors);
    }

    /// <summary>
    /// Restores one removed row, bringing it back into the active set. Returns 204 No Content on
    /// success.
    /// </summary>
    /// <param name="id">The identifier of the removed entity to restore.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>204 No Content on success, or a Problem Details error response.</returns>
    [HttpPost("{id}/restore")]
    [Idempotent]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status403Forbidden, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status409Conflict, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult> RestoreAsync(
        TIdentifierType id,
        CancellationToken cancellationToken = default)
    {
        var result = await RestoreHandler
            .HandleAsync(new RestoreEntityCommand<TEntity, TIdentifierType>(id), cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure
            ? HandleFailure(result.Errors)
            : NoContent();
    }
}
