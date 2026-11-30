namespace MMCA.Common.Infrastructure.Persistence.DbContexts;

/// <summary>
/// Where an <see cref="IModelContributor"/> runs inside <see cref="ApplicationDbContext"/>'s
/// <c>OnModelCreating</c>, relative to the three passes that walk every entity type already in the
/// model: the soft-delete query filter, the tenant query filter and the concurrency token.
/// </summary>
public enum ModelContributorPhase
{
    /// <summary>
    /// Before the entity passes, beside the module entity configurations, so the passes see the
    /// contributed entity types: an <c>IAuditableEntity</c> gets the soft-delete filter and its
    /// concurrency token, an <c>ITenantEntity</c> the tenant filter. The phase for an auditable or
    /// tenant-owned table.
    /// </summary>
    BeforeEntityPasses = 0,

    /// <summary>
    /// After the entity passes and after the framework's own outbox, inbox and internal-command
    /// tables, so no pass touches the contributed entity types. The phase for a table that carries no
    /// soft delete, tenant or concurrency semantics of its own.
    /// </summary>
    AfterEntityPasses = 1,
}
