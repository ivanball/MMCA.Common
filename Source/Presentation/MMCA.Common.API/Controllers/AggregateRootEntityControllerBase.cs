using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Asp.Versioning;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Idempotency;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Crud;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;

namespace MMCA.Common.API.Controllers;

/// <summary>
/// Extends <see cref="EntityControllerBase{TEntity, TEntityDTO, TIdentifierType}"/> with Create (POST) and
/// Delete (DELETE) endpoints for aggregate root entities. The Create endpoint is decorated with
/// <see cref="IdempotentAttribute"/> to prevent duplicate resource creation from retried requests.
/// </summary>
/// <typeparam name="TEntity">The aggregate root entity type.</typeparam>
/// <typeparam name="TEntityDTO">The DTO returned to clients.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
/// <typeparam name="TCreateRequest">The request object for entity creation, must implement <see cref="ICreateRequest"/>.</typeparam>
[ApiController]
[Route("[controller]")]
[ApiVersion("1.0")]
public abstract class AggregateRootEntityControllerBase<
    TEntity,
    TEntityDTO,
    TIdentifierType,
    TCreateRequest>(
    IEntityQueryService<TEntity, TEntityDTO, TIdentifierType> queryService,
    ICommandHandler<TCreateRequest, Result<TEntityDTO>> createHandler,
    ICommandHandler<DeleteEntityCommand<TEntity, TIdentifierType>, Result> deleteHandler,
#pragma warning disable S6672 // Logger category intentionally matches the base controller; ILogger<T> is not covariant, so the base ctor requires this exact type
    ILogger<EntityControllerBase<TEntity, TEntityDTO, TIdentifierType>> logger)
#pragma warning restore S6672
    : EntityControllerBase<TEntity, TEntityDTO, TIdentifierType>(queryService, logger)
    , IAggregateRootEntityControllerBase<TEntityDTO, TIdentifierType, TCreateRequest>
    where TEntity : AuditableAggregateRootEntity<TIdentifierType>
    where TEntityDTO : IBaseDTO<TIdentifierType>
    where TIdentifierType : notnull
    where TCreateRequest : ICreateRequest
{
    /// <summary>
    /// Gets the create command handler for use in derived controllers that override <see cref="CreateAsync"/>.
    /// </summary>
    protected ICommandHandler<TCreateRequest, Result<TEntityDTO>> CreateHandler { get; } = createHandler;

    /// <summary>
    /// Name of the route that <see cref="CreateAsync"/> links the new resource to, when the derived
    /// controller declares one. Defaults to the <c>Get{EntityName}ById</c> convention; override it
    /// when the controller names its by-id route differently.
    /// </summary>
    protected virtual string GetByIdRouteName => $"Get{EntityName}ById";

    /// <summary>
    /// Creates a new entity. The <see cref="IdempotentAttribute"/> ensures that retried requests
    /// with the same <c>Idempotency-Key</c> header return the original response without re-executing
    /// the command. On success, returns 201 Created with a Location header pointing to the new resource.
    /// </summary>
    /// <param name="request">The creation request payload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The created entity DTO with a 201 status, or a Problem Details error response.</returns>
    /// <remarks>
    /// The Location is resolved here, before the result is returned, and never left to the result
    /// to resolve. A <c>CreatedAtRoute</c> naming a route the derived controller does not declare
    /// throws only when the result EXECUTES, after the entity was saved, so the client received a
    /// 500 for a create that had succeeded. The named route (<see cref="GetByIdRouteName"/>) is used
    /// when it resolves; otherwise the Location is the new id appended to the collection path this
    /// POST was made to, which is where the inherited <c>GET {id}</c> answers.
    /// </remarks>
    [HttpPost]
    [Idempotent]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status500InternalServerError, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult<TEntityDTO>> CreateAsync(
        [FromBody, Required] TCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        var result = await CreateHandler.HandleAsync(request, cancellationToken).ConfigureAwait(false);

        if (!result.TryGetValue(out var created))
        {
            return HandleFailure(result.Errors);
        }

        // Link answers an absolute URL; the fallback is host-relative. Each is parsed with its own
        // kind, because RelativeOrAbsolute reads "/x/1" as a file URI on Unix.
        var location = Url.Link(GetByIdRouteName, new { id = created.Id }) is { } link
            ? new Uri(link, UriKind.Absolute)
            : new Uri(CollectionMemberPath(created.Id), UriKind.Relative);

        return Created(location, created);
    }

    /// <summary>
    /// Deletes an entity by its identifier. Returns 204 No Content on success.
    /// </summary>
    /// <param name="id">The identifier of the entity to delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>204 No Content on success, or a Problem Details error response.</returns>
    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status500InternalServerError, Type = typeof(ProblemDetails))]
    public virtual async Task<ActionResult> DeleteAsync(
        TIdentifierType id,
        CancellationToken cancellationToken = default)
    {
        if (!HandlersApplyScope
            && await RefuseOutOfScopeWriteAsync(id, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        var result = await deleteHandler.HandleAsync(new DeleteEntityCommand<TEntity, TIdentifierType>(id), cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.IsFailure
            ? HandleFailure(result.Errors)
            : NoContent();
    }

    /// <summary>
    /// Whether the built-in write endpoints (<see cref="DeleteAsync"/> here, and <c>UpdateAsync</c>
    /// on <see cref="CrudEntityControllerBase{TEntity, TEntityDTO, TIdentifierType, TCreateRequest, TUpdateRequest}"/>)
    /// refuse an entity the caller's read specification excludes. Defaults to <see langword="true"/>:
    /// a caller who cannot read an entity cannot change or delete it either, and gets the same 404
    /// the read endpoint answers, so the response does not reveal that the entity exists. Override
    /// it to return <see langword="false"/> only where writes are deliberately broader than reads. It has
    /// no effect where an <c>IEntityScopeProvider</c> is registered for the entity: the write handlers
    /// apply its scope themselves.
    /// </summary>
    protected virtual bool ScopeWritesToReadSpecification => true;

    /// <summary>
    /// Whether an <see cref="Application.UseCases.Crud.Scoping.IEntityScopeProvider{TEntity, TIdentifierType}"/>
    /// is registered for the entity, in which case the built-in write handlers apply the scope in
    /// their own load (STRIDE-E-003) and the built-in endpoints skip the
    /// <see cref="RefuseOutOfScopeWriteAsync"/> pre-check read.
    /// </summary>
    private protected bool HandlersApplyScope =>
        Scoping.EntityReadScope.HandlersApplyScope<TEntity, TIdentifierType>(HttpContext);

    /// <summary>
    /// Refuses a write to an entity outside the caller's read scope. When
    /// <see cref="ScopeWritesToReadSpecification"/> is on and
    /// <see cref="EntityControllerBase{TEntity, TEntityDTO, TIdentifierType}.GetReadSpecificationAsync"/>
    /// returns a specification, the entity is looked up through it; a miss answers the same failure
    /// <c>GET {id}</c> answers (404), and the write is not sent. A <see langword="null"/>
    /// specification (an unscoped caller) costs no extra read.
    /// </summary>
    /// <param name="id">The identifier of the entity about to be written.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The failure response to return, or <see langword="null"/> when the write may proceed.</returns>
    /// <remarks>
    /// <para>
    /// Only the built-in endpoints call this. A custom write action on a derived controller that
    /// loads an entity by id should call it first as well.
    /// </para>
    /// <para>
    /// With an <see cref="Application.UseCases.Crud.Scoping.IEntityScopeProvider{TEntity, TIdentifierType}"/>
    /// registered for the entity, the built-in update, delete and child-entity handlers apply the
    /// scope in the query that loads the target (STRIDE-E-003), so the built-in endpoints skip this
    /// check and the write costs one query. A custom action still runs it, as defense in depth.
    /// </para>
    /// </remarks>
    protected async Task<ActionResult?> RefuseOutOfScopeWriteAsync(TIdentifierType id, CancellationToken cancellationToken)
    {
        if (!ScopeWritesToReadSpecification)
        {
            return null;
        }

        var specification = await GetReadSpecificationAsync(cancellationToken).ConfigureAwait(false);
        if (specification is null)
        {
            return null;
        }

        var result = await QueryService.GetByIdAsync(
            id,
            includeFKs: false,
            includeChildren: false,
            specification: specification,
            fields: null,
            asTracking: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? HandleFailure(result.Errors) : null;
    }

    /// <summary>
    /// The path of a collection member: the request's own path (the collection this POST targeted)
    /// with the escaped id appended. Relative to the host, which RFC 9110 permits for Location.
    /// </summary>
    private string CollectionMemberPath(TIdentifierType id)
    {
        var collection = (Request.PathBase + Request.Path).Value?.TrimEnd('/') ?? string.Empty;
        var segment = Uri.EscapeDataString(Convert.ToString(id, CultureInfo.InvariantCulture) ?? string.Empty);
        return string.Concat(collection, "/", segment);
    }
}
