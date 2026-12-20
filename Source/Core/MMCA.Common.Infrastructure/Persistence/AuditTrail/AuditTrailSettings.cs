using System.ComponentModel.DataAnnotations;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;

namespace MMCA.Common.Infrastructure.Persistence.AuditTrail;

/// <summary>
/// Configuration for the entity change-history trail, bound from the <c>AuditTrail</c> section.
/// Every property has a default, so a host that opts in only needs <c>AuditTrail:Enabled</c>.
/// </summary>
/// <remarks>
/// <see cref="Enabled"/> is the single gate: it decides both whether changes are recorded and
/// whether the <c>AuditTrailEntries</c> table is mapped into the model at all. A host that leaves
/// it false has exactly the model it had before the trail existed, so its migrations never see the
/// table.
/// </remarks>
public sealed class AuditTrailSettings
{
    /// <summary>Configuration section name used for options binding.</summary>
    public static readonly string SectionName = "AuditTrail";

    /// <summary>
    /// Gets a value indicating whether changes to <c>IAuditedEntity</c> entities are recorded.
    /// Defaults to <see langword="false"/>: adopting the framework must never add a table or a
    /// write per change to a host that did not ask for one.
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// Gets the number of days a trail row is kept before <c>AuditTrailCleanupJob</c> purges it.
    /// Defaults to <c>90</c>. <c>0</c> turns the purge off: rows are kept until an operator removes
    /// them, the same meaning <c>0</c> has for the outbox, internal-command and refresh-session
    /// retention settings.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Retention only happens if the host also runs the scheduler (<c>AddScheduledJobs</c> plus
    /// <c>Scheduler:Enabled</c>). Without it the trail still records and this value is inert: the
    /// table grows until an operator prunes it.
    /// </para>
    /// <para>
    /// <b>Choosing <c>0</c> is a data-protection decision, not a tuning one.</b> The retention window
    /// is the backstop for a value that reached the trail before it was classified: a property the
    /// erasure path overwrites but <c>[Pii]</c> does not cover keeps its earlier value in the trail
    /// until the row ages out (ADR-075). With the purge off that value is kept indefinitely, so a
    /// host that sets <c>0</c> owns the removal of a data subject's trail rows itself, and the growth
    /// of the table.
    /// </para>
    /// </remarks>
    [Range(0, 3650)]
    public int RetentionDays { get; init; } = 90;

    /// <summary>
    /// Gets the engine whose <c>Default</c> database serves a trail read or an explicit trail write
    /// that the entity's own database does not. Trail rows are written to every relational source
    /// alongside the data they describe, and <c>IAuditTrailReader</c> / <c>IAuditTrailWriter</c>
    /// follow the entity to its own database; this is the fallback for an entity type name no entity
    /// configuration claims and for an entity held in a non-relational source. In a single-database
    /// host it names the one database. Defaults to <see cref="DataSource.SQLServer"/>. Cosmos DB is
    /// not a valid value (the table is relational).
    /// </summary>
    public DataSource DataSource { get; init; } = DataSource.SQLServer;
}
