using System.Linq.Expressions;
using MMCA.Common.Domain.Entities;

namespace MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

/// <summary>
/// Focused interface for single-entity lookups by ID.
/// Prefer this over <see cref="IReadRepository{TEntity,TIdentifierType}"/> when a handler
/// only needs <c>GetByIdAsync</c> or <c>ExistsAsync</c>: this signals minimal data access.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
/// <remarks>
/// <para>
/// Every <c>ignoreQueryFilters</c> parameter on this interface means "include soft-deleted rows",
/// nothing more. It drops the named <c>SoftDelete</c> filter and leaves the named <c>Tenant</c>
/// filter applied.
/// </para>
/// <para>
/// A read whose includes name a list (a collection navigation) is not one statement: every list is read
/// by a statement of its own, after the entity. Another writer can commit between two of them, so the
/// parts of one result can be of different moments. A rule that must not see such a mix reads through
/// <see cref="IEntityQuerier{TEntity, TIdentifierType}.GetProjectedAsync{TResult}"/> with the lists in
/// the projection, which is one statement.
/// </para>
/// </remarks>
public interface IEntityReader<TEntity, TIdentifierType>
    where TEntity : AuditableBaseEntity<TIdentifierType>
    where TIdentifierType : notnull
{
    /// <summary>
    /// Retrieves a single entity by its primary key, TRACKED: a change made to it is stored by the next
    /// save. To read without tracking use the overload with includes (an empty list is fine).
    /// </summary>
    Task<TEntity?> GetByIdAsync(
        TIdentifierType id,
        CancellationToken cancellationToken = default);

    /// <summary>Retrieves a single entity by its primary key with navigation properties eagerly loaded.</summary>
    /// <param name="id">The primary key.</param>
    /// <param name="includes">Navigation properties to eager-load. A list among them is read by a statement of its own (see the remarks of this interface).</param>
    /// <param name="asTracking">
    /// Whether to track the entity and everything included with it. It has no default, because the
    /// overload without includes tracks: a caller that changes the entity passes <see langword="true"/>,
    /// or its changes are silently not stored.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The entity, or <see langword="null"/>.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0026:Do not add multiple public overloads with optional parameters", Justification = "Both overloads predate the rule; this one only lost a default value, and the required includes and asTracking arguments keep the two apart")]
    Task<TEntity?> GetByIdAsync(
        TIdentifierType id,
        IEnumerable<string> includes,
        bool asTracking,
        CancellationToken cancellationToken = default);

    /// <summary>Retrieves multiple entities by their primary keys in one read instead of one per key.</summary>
    /// <param name="ids">The collection of primary keys to look up.</param>
    /// <param name="includes">Navigation properties to eager-load. A list among them is read by a statement of its own (see the remarks of this interface).</param>
    /// <param name="asTracking">Whether to track the returned entities for changes.</param>
    /// <param name="ignoreQueryFilters">
    /// Whether to include soft-deleted rows. It drops the <c>SoftDelete</c> global query filter and
    /// <b>only</b> that one: the <c>Tenant</c> filter stays in force, so a caller asking for deleted
    /// rows can never read another tenant's data.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A read-only collection of matching entities (may be fewer than requested if some IDs don't exist).</returns>
    Task<IReadOnlyCollection<TEntity>> GetByIdsAsync(
        IEnumerable<TIdentifierType> ids,
        IEnumerable<string>? includes = null,
        bool asTracking = false,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default);

    /// <summary>Checks whether an entity with the given id exists.</summary>
    Task<bool> ExistsAsync(
        TIdentifierType id,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default);

    /// <summary>Checks whether any entity matches the predicate.</summary>
    Task<bool> ExistsAsync(
        Expression<Func<TEntity, bool>> where,
        bool ignoreQueryFilters = false,
        CancellationToken cancellationToken = default);
}
