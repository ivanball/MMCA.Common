using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;

namespace MMCA.Common.Application.Interfaces.Mapping;

/// <summary>
/// What a generic list read is asked for. Every member is optional: an empty request reads every row
/// the caller may see, up to the framework ceiling.
/// </summary>
/// <remarks>
/// List reads never track entities. A specification that needs tracking asks for it itself
/// (<c>QuerySpecification.WithTracking</c>).
/// </remarks>
/// <typeparam name="TEntity">The domain entity type.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
public sealed record EntityListRequest<TEntity, TIdentifierType>
    where TEntity : AuditableBaseEntity<TIdentifierType>
    where TIdentifierType : notnull
{
    /// <summary>Gets the authorization or business rule that scopes the rows, or null for no scope.</summary>
    public ISpecification<TEntity, TIdentifierType>? Specification { get; init; }

    /// <summary>Gets the client filters, as property name to (operator, value) pairs.</summary>
    public Dictionary<string, (string Operator, string Value)>? Filters { get; init; }

    /// <summary>Gets the property name to sort by.</summary>
    public string? SortColumn { get; init; }

    /// <summary>Gets the sort direction, "asc" or "desc".</summary>
    public string? SortDirection { get; init; }

    /// <summary>Gets the comma-separated list of fields to include in the response.</summary>
    public string? Fields { get; init; }

    /// <summary>Gets the 1-based page number. The read is paged only when the page size is set too.</summary>
    public int? PageNumber { get; init; }

    /// <summary>Gets the number of rows per page. The read is paged only when the page number is set too.</summary>
    public int? PageSize { get; init; }

    /// <summary>Gets a value indicating whether foreign-key reference navigations are included.</summary>
    public bool IncludeFKs { get; init; }

    /// <summary>Gets a value indicating whether child collection navigations are included.</summary>
    public bool IncludeChildren { get; init; }
}
