using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;

namespace MMCA.Common.Application.Interfaces.Mapping;

/// <summary>What a generic single-row read is asked for. Only the id is required.</summary>
/// <typeparam name="TEntity">The domain entity type.</typeparam>
/// <typeparam name="TIdentifierType">The entity's primary key type.</typeparam>
public sealed record EntityByIdRequest<TEntity, TIdentifierType>
    where TEntity : AuditableBaseEntity<TIdentifierType>
    where TIdentifierType : notnull
{
    /// <summary>Gets the id of the row to read.</summary>
    public required TIdentifierType Id { get; init; }

    /// <summary>
    /// Gets the authorization or business rule that scopes the read, or null for no scope. A row outside
    /// the scope answers not found, exactly as a missing row does.
    /// </summary>
    public ISpecification<TEntity, TIdentifierType>? Specification { get; init; }

    /// <summary>Gets the comma-separated list of fields to include in the response.</summary>
    public string? Fields { get; init; }

    /// <summary>Gets a value indicating whether foreign-key reference navigations are included.</summary>
    public bool IncludeFKs { get; init; }

    /// <summary>Gets a value indicating whether child collection navigations are included.</summary>
    public bool IncludeChildren { get; init; }
}
