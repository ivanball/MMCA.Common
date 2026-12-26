using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Scheduling;

/// <summary>
/// Maps the <see cref="ScheduledJobEntry"/> table (the recurring job store), the model contributor
/// <c>AddScheduledJobs</c> registers (ADR-148). Two conditions, both required.
/// <c>Scheduler:Enabled</c> keeps the table out of the model of a host that never opted in, so its
/// migrations never see the table. The <c>Default</c>-source
/// condition keeps the table in exactly one database: jobs are host-scoped, unlike the outbox, which
/// exists once per physical source.
/// </summary>
/// <param name="settings">The bound <c>Scheduler</c> settings.</param>
internal sealed class ScheduledJobModelContributor(IOptions<SchedulerSettings> settings) : IModelContributor
{
    /// <inheritdoc />
    public ModelContributorPhase Phase => ModelContributorPhase.AfterEntityPasses;

    /// <inheritdoc />
    public bool AppliesTo(PhysicalDataSource source) =>
        settings.Value.Enabled
        && string.Equals(source.Key.Name, DataSourceKey.DefaultName, StringComparison.Ordinal);

    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder, DataSource engine) =>
        modelBuilder.Entity<ScheduledJobEntry>(entity =>
        {
            entity.ToTable("ScheduledJobs", "dbo");
            entity.HasKey(e => e.JobName);
            entity.Property(e => e.JobName).HasMaxLength(ScheduledJobRunner.MaxJobNameLength).IsUnicode(false);
            entity.Property(e => e.CronExpression).IsRequired().HasMaxLength(ScheduledJobRunner.MaxCronExpressionLength).IsUnicode(false);
            entity.Property(e => e.LastOutcome).HasMaxLength(32).IsUnicode(false);
            entity.Property(e => e.LastError).HasMaxLength(2048);

            // Claim path (ScheduledJobRunner): due rows, earliest first. Deliberately NOT filtered to
            // unlocked rows: the poll must also find rows whose lease has EXPIRED (that is how a dead
            // replica's work is reclaimed), and "LockedUntil IS NULL" would hide exactly those. The
            // lease columns ride along as included columns instead, so the predicate is answered from
            // the index without a key lookup per candidate row. The engine picks the provider's own
            // INCLUDE annotation (IDataSourceEngine.IncludeColumns).
            DataSourceEngines.For(engine).IncludeColumns(
                    entity.HasIndex(e => e.NextRunOn),
                    nameof(ScheduledJobEntry.LockedUntil),
                    nameof(ScheduledJobEntry.LockToken))
                .HasDatabaseName("IX_ScheduledJobs_NextRunOn");
        });
}
