using System.Linq.Expressions;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;

namespace MMCA.Common.Application.Interfaces.Mapping;

/// <summary>
/// Provides generic query operations (GetAll, GetById, Exists) with support for
/// navigation includes, dynamic filtering, sorting, pagination, and field projection.
/// When no field subset is requested the typed DTOs are returned as-is (no per-row
/// shaping cost); an explicit <c>fields</c> selection returns dynamically shaped objects.
/// Both serialize to the same camelCase JSON.
/// </summary>
/// <typeparam name="TEntity">The domain entity type.</typeparam>
/// <typeparam name="TEntityDTO">The DTO type for entity mapping.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
public interface IEntityQueryService<TEntity, TEntityDTO, TIdentifierType>
    where TEntity : AuditableBaseEntity<TIdentifierType>
    where TEntityDTO : IBaseDTO<TIdentifierType>
    where TIdentifierType : notnull
{
    /// <summary>Gets the DTO mapper for manual entity-to-DTO conversion outside the query pipeline.</summary>
    IEntityDTOMapper<TEntity, TEntityDTO, TIdentifierType> DTOMapper { get; }

    /// <summary>
    /// Retrieves all entities with optional navigation includes, specification criteria, and field projection.
    /// </summary>
    /// <param name="includeFKs">Whether to include FK reference navigations.</param>
    /// <param name="includeChildren">Whether to include child collection navigations.</param>
    /// <param name="specification">Optional specification for authorization/business rule filtering.</param>
    /// <param name="fields">Comma-separated list of fields to include in the response.</param>
    /// <param name="asTracking">Whether to track entities in the EF change tracker.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A paged result of DTOs (typed, or shaped when a field subset was requested).</returns>
    Task<Result<PagedCollectionResult<object>>> GetAllAsync(
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        string? fields = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves entities with full query capabilities: filtering, sorting, pagination, and field projection.
    /// </summary>
    /// <param name="includeFKs">Whether to include FK reference navigations.</param>
    /// <param name="includeChildren">Whether to include child collection navigations.</param>
    /// <param name="specification">Optional specification for authorization/business rule filtering.</param>
    /// <param name="filters">Dynamic filters as property name to (operator, value) pairs.</param>
    /// <param name="sortColumn">The property name to sort by.</param>
    /// <param name="sortDirection">"asc" or "desc".</param>
    /// <param name="fields">Comma-separated list of fields to include in the response.</param>
    /// <param name="pageNumber">1-based page number for pagination.</param>
    /// <param name="pageSize">Number of items per page.</param>
    /// <param name="asTracking">Whether to track entities in the EF change tracker.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A paged result of DTOs (typed, or shaped when a field subset was requested) with pagination metadata.</returns>
    Task<Result<PagedCollectionResult<object>>> GetAllAsync(
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        Dictionary<string, (string Operator, string Value)>? filters = null,
        string? sortColumn = null,
        string? sortDirection = null,
        string? fields = null,
        int? pageNumber = null,
        int? pageSize = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves entities as lightweight id/name pairs for dropdown/lookup scenarios.
    /// </summary>
    /// <param name="nameProperty">The entity property to use as the display name.</param>
    /// <param name="where">Optional filter expression.</param>
    /// <param name="asTracking">Whether to track entities in the EF change tracker.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Up to <see cref="MMCA.Common.Application.Services.Query.EntityQueryPipeline.MaxUnboundedResultLimit"/>
    /// id/name lookup pairs ordered by the name property, or a failure when the name property is
    /// outside the response contract or fails field validation.
    /// </returns>
    /// <remarks>
    /// A string name is ordered by its value. A non-string name is ordered by its raw value
    /// server-side and formatted with <c>ToString()</c> afterwards, so the order follows the
    /// property's own type, not the display string. There is no ordering parameter, because the
    /// repository's lookup read has no ordering hook.
    /// </remarks>
    Task<Result<IReadOnlyCollection<BaseLookup<TIdentifierType>>>> GetAllForLookupAsync(
        string nameProperty,
        Expression<Func<TEntity, bool>>? where = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves a single entity by its identifier, returning the full entity for use in command handlers.
    /// </summary>
    /// <param name="idValue">The identifier value as a string.</param>
    /// <param name="idField">The property name to filter by (defaults to "Id").</param>
    /// <param name="includeFKs">Whether to include FK reference navigations.</param>
    /// <param name="includeChildren">Whether to include child collection navigations.</param>
    /// <param name="specification">Optional specification scoping the read: its criteria, soft-delete scope, includes and tracking apply exactly as on the list read; its ordering and paging do not.</param>
    /// <param name="fields">Comma-separated list of fields to include.</param>
    /// <param name="asTracking">Whether to track the entity in the EF change tracker.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The entity or a NotFound error.</returns>
    Task<Result<TEntity>> GetEntityByIdAsync(
        string idValue,
        string? idField = null,
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        string? fields = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves a single entity by its identifier, returning its DTO
    /// (typed, or shaped when a field subset was requested).
    /// </summary>
    /// <param name="id">The typed identifier value.</param>
    /// <param name="includeFKs">Whether to include FK reference navigations.</param>
    /// <param name="includeChildren">Whether to include child collection navigations.</param>
    /// <param name="specification">Optional specification scoping the read: its criteria, soft-delete scope, includes and tracking apply exactly as on the list read; its ordering and paging do not.</param>
    /// <param name="fields">Comma-separated list of fields to include in the response.</param>
    /// <param name="asTracking">Whether to track the entity in the EF change tracker.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The DTO or a NotFound error.</returns>
    Task<Result<object>> GetByIdAsync(
        TIdentifierType id,
        bool includeFKs = false,
        bool includeChildren = false,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        string? fields = null,
        bool asTracking = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether any entity matches the given predicate.
    /// </summary>
    /// <param name="where">The filter predicate.</param>
    /// <param name="ignoreQueryFilters">Whether to bypass global query filters (e.g. soft-delete).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> if a matching entity exists.</returns>
    Task<bool> ExistsAsync(
        Expression<Func<TEntity, bool>> where,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns one keyset ("seek") page of DTOs: the rows after <see cref="KeysetPageRequest.Cursor"/>,
    /// ordered by the single <see cref="KeysetPageRequest.SortColumn"/> (a DTO name, validated against
    /// the response contract) with <c>Id</c> as tie-break, plus the cursor of the next page.
    /// </summary>
    /// <param name="request">The page size, sort column, direction, cursor and optional filters.</param>
    /// <param name="specification">Optional specification whose <c>Criteria</c> scopes the page.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The page, or a failure: a validation failure for an unknown sort column, a malformed cursor or
    /// an invalid filter.
    /// </returns>
    /// <remarks>
    /// <see cref="KeysetPageRequest.Filters"/> (DTO names) is validated exactly as the list read
    /// validates its filter dictionary (same errors, same DTO-to-entity mapping and response contract)
    /// and narrows the set before the keyset seek and the page size. The cursor does not carry the
    /// filters, so a caller sends the same filters with every page. No includes or field projection
    /// apply.
    /// </remarks>
    Task<Result<KeysetCollectionResult<TEntityDTO>>> GetPageByCursorAsync(
        KeysetPageRequest request,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns one page of the change feed: every row whose <c>LastModifiedOn</c> is at or after
    /// <paramref name="since"/> (soft-deleted rows included), ordered by <c>(LastModifiedOn, Id)</c>
    /// ascending, each as an upsert carrying the mapped DTO or as a tombstone carrying no item.
    /// </summary>
    /// <param name="since">
    /// The inclusive lower bound, or <see langword="null"/> for no time bound. A local value is converted
    /// to UTC and an unspecified one is taken as UTC.
    /// </param>
    /// <param name="cursor">The opaque cursor of the previous page, or <see langword="null"/> for the first page.</param>
    /// <param name="pageSize">The number of changes to return (clamped by the keyset read).</param>
    /// <param name="specification">Optional scope, ANDed with the time bound.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The page of changes, or a failure: a validation failure for a malformed cursor.
    /// </returns>
    /// <remarks>
    /// The client pages with the same <paramref name="since"/> until the next cursor is null, then keeps
    /// the largest <c>ChangedOn</c> as its next <paramref name="since"/>. Because the bound is inclusive,
    /// boundary rows come again and are applied idempotently. A row that left the scope without being
    /// deleted yields no tombstone.
    /// </remarks>
    Task<Result<KeysetCollectionResult<EntityChange<TEntityDTO, TIdentifierType>>>> GetChangesSinceAsync(
        DateTime? since,
        string? cursor,
        int pageSize,
        ISpecification<TEntity, TIdentifierType>? specification = null,
        CancellationToken cancellationToken = default);
}
