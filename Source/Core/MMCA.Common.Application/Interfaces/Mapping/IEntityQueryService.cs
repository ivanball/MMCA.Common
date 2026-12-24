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
    /// <summary>
    /// Retrieves entities with full query capabilities: filtering, sorting, pagination, and field projection.
    /// </summary>
    /// <param name="request">What to read: scope, filters, sort, page, fields and includes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A paged result of DTOs (typed, or shaped when a field subset was requested) with pagination metadata.</returns>
    Task<Result<PagedCollectionResult<object>>> GetAllAsync(
        EntityListRequest<TEntity, TIdentifierType> request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves entities as lightweight id/name pairs for dropdown/lookup scenarios.
    /// </summary>
    /// <param name="nameProperty">The entity property to use as the display name.</param>
    /// <param name="where">Optional filter expression.</param>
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
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves a single entity by its identifier, returning its DTO
    /// (typed, or shaped when a field subset was requested).
    /// </summary>
    /// <param name="request">
    /// Which row to read and how. Its specification scopes the read as it does on the list read
    /// (criteria, soft-delete scope, includes and tracking); its ordering and paging do not apply.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The DTO or a NotFound error.</returns>
    Task<Result<object>> GetByIdAsync(
        EntityByIdRequest<TEntity, TIdentifierType> request,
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
