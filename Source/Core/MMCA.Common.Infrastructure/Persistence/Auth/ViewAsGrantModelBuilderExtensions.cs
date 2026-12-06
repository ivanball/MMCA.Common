using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.ViewAs;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Persistence.Auth;

/// <summary>
/// Maps the <see cref="ViewAsGrant"/> table into a consumer's model (ADR-137). Applied by
/// <see cref="ViewAsGrantModelContributor"/> to the one context whose source is named by
/// <c>ViewAs:DataSourceName</c>, and only while <c>ViewAs:Enabled</c> and <c>ViewAs:HostsGrantStore</c> are true, so a host that never
/// opts in keeps a byte-identical model (the refresh-session precedent).
/// </summary>
public static class ViewAsGrantModelBuilderExtensions
{
    /// <summary>The table name the configuration maps to.</summary>
    public const string TableName = "ViewAsGrants";

    /// <summary>The <c>(TargetUserId, GrantedAt)</c> index backing the viewed account's history.</summary>
    public const string TargetIndexName = "IX_ViewAsGrants_TargetUserId_GrantedAt";

    /// <summary>The <c>GrantedAt</c> index backing the retention sweep.</summary>
    public const string GrantedAtIndexName = "IX_ViewAsGrants_GrantedAt";

    /// <summary>Configures <see cref="ViewAsGrant"/> on the given model.</summary>
    /// <param name="modelBuilder">The model builder to configure.</param>
    /// <param name="schema">Table schema; defaults to <c>dbo</c>, matching the framework's own tables.</param>
    /// <returns>The same model builder, for chaining.</returns>
    public static ModelBuilder ApplyViewAsGrantConfiguration(this ModelBuilder modelBuilder, string? schema = "dbo")
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<ViewAsGrant>(entity =>
        {
            entity.ToTable(TableName, schema);
            entity.HasKey(e => e.Id);

            // The primary key IS the per-request lookup (the token's vag claim), so the guard's check
            // is one seek. No other columns are read on that path.
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Reason).IsRequired().HasMaxLength(ViewAsGrant.ReasonMaxLength);
            entity.Property(e => e.EndedAt);

            // The support access log's display snapshots (emails at grant time). Nullable: a row
            // written before the snapshot has none, and erasure blanks the erased account's.
            entity.Property(e => e.StaffDisplay).HasMaxLength(ViewAsGrant.DisplayMaxLength);
            entity.Property(e => e.TargetDisplay).HasMaxLength(ViewAsGrant.DisplayMaxLength);

            // History path: the viewed account's grants, newest first.
            entity.HasIndex(e => new { e.TargetUserId, e.GrantedAt })
                  .HasDatabaseName(TargetIndexName);

            // Retention path: rows issued before the cutoff.
            entity.HasIndex(e => e.GrantedAt)
                  .HasDatabaseName(GrantedAtIndexName);
        });

        return modelBuilder;
    }
}

/// <summary>
/// The model contributor <c>AddInfrastructure</c> registers beside the <c>ViewAs</c> settings and the
/// grant store (ADR-137, ADR-148): the <c>ViewAsGrants</c> table belongs in a model only while
/// <c>ViewAs:Enabled</c> AND <c>ViewAs:HostsGrantStore</c> are true (a multi-service host's other
/// services check a shared-cache marker instead, so their models stay unchanged) AND the context
/// targets the source <c>ViewAs:DataSourceName</c> names.
/// </summary>
/// <param name="settings">The bound <c>ViewAs</c> settings.</param>
internal sealed class ViewAsGrantModelContributor(IOptions<ViewAsSettings> settings) : IModelContributor
{
    /// <inheritdoc />
    public ModelContributorPhase Phase => ModelContributorPhase.AfterEntityPasses;

    /// <inheritdoc />
    public bool AppliesTo(PhysicalDataSource source) =>
        settings.Value.Enabled
        && settings.Value.HostsGrantStore
        && string.Equals(source.Key.Name, settings.Value.DataSourceName, StringComparison.Ordinal);

    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder, DataSource engine) =>
        modelBuilder.ApplyViewAsGrantConfiguration();
}
