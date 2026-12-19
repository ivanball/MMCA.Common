using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Persistence.AuditTrail;

/// <summary>
/// Maps the <see cref="AuditTrailEntry"/> table (the change history), the model contributor
/// <c>AddAuditTrail</c> registers (ADR-148). One condition only, unlike the scheduler:
/// <c>AuditTrail:Enabled</c>. The trail table belongs in EVERY relational source, because a trail row
/// must commit in the same transaction as the change it describes, and a transaction does not span
/// databases (the outbox precedent, not the host-scoped job table).
/// </summary>
/// <param name="settings">The bound <c>AuditTrail</c> settings.</param>
internal sealed class AuditTrailModelContributor(IOptions<AuditTrailSettings> settings) : IModelContributor
{
    /// <inheritdoc />
    public ModelContributorPhase Phase => ModelContributorPhase.AfterEntityPasses;

    /// <inheritdoc />
    public bool AppliesTo(PhysicalDataSource source) => settings.Value.Enabled;

    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder, DataSource engine) =>
        modelBuilder.Entity<AuditTrailEntry>(entity =>
        {
            entity.ToTable("AuditTrailEntries", "dbo");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EntityType).IsRequired().HasMaxLength(256).IsUnicode(false);
            entity.Property(e => e.EntityKey).IsRequired().HasMaxLength(128);
            entity.Property(e => e.PropertyName).HasMaxLength(128).IsUnicode(false);
            entity.Property(e => e.Operation).IsRequired().HasMaxLength(16).IsUnicode(false);
            entity.Property(e => e.CorrelationId).HasMaxLength(64).IsUnicode(false);
            entity.Property(e => e.TenantId).HasMaxLength(64).IsUnicode(false);

            // Read path: one entity's history, newest or oldest first. Every shipped query and every
            // consumer screen asks the same question, so the index carries the whole predicate plus
            // the sort (scanned forward or backward, one index serves both orders).
            entity.HasIndex(e => new { e.EntityType, e.EntityKey, e.ChangedOn })
                  .HasDatabaseName("IX_AuditTrailEntries_Entity");

            // Retention path (AuditTrailCleanupJob): rows older than the cutoff, across all types.
            // The read index above leads with EntityType, so without this the nightly sweep scans
            // the largest table the framework writes (the outbox precedent).
            entity.HasIndex(e => e.ChangedOn)
                  .HasDatabaseName("IX_AuditTrailEntries_ChangedOn");
        });
}
