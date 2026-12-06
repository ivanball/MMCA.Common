using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.Permissions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Persistence.Auth;

/// <summary>
/// Maps the <see cref="PermissionGrant"/> table into a consumer's model.
/// <para>
/// <b>Opt-in, like the refresh sessions (here registering the contributor is the opt-in).</b> Grants are Identity-module data: one database
/// owns them, and mapping them everywhere would put an empty <c>PermissionGrants</c> table in the
/// migrations of every other module's database. <see cref="PermissionGrantModelContributor"/> calls
/// this only for the context whose source is named by the grant settings' <c>DataSourceName</c>, and
/// only when the host called <c>AddStoredPermissionGrants</c> (which registers the contributor); a host
/// with its own context class can call it from its own
/// <c>OnModelCreating</c> instead.
/// </para>
/// </summary>
public static class PermissionGrantModelBuilderExtensions
{
    /// <summary>The table name the configuration maps to.</summary>
    public const string TableName = "PermissionGrants";

    /// <summary>The unique index over role plus permission, which is what makes a grant idempotent.</summary>
    public const string RolePermissionIndexName = "IX_PermissionGrants_Role_Permission";

    /// <summary>
    /// Configures <see cref="PermissionGrant"/> on the given model. Call it from the Identity
    /// database's context (after <c>base.OnModelCreating(modelBuilder)</c>).
    /// </summary>
    /// <param name="modelBuilder">The model builder to configure.</param>
    /// <param name="schema">Table schema; defaults to <c>dbo</c>, matching the framework's own tables.</param>
    /// <returns>The same model builder, for chaining.</returns>
    public static ModelBuilder ApplyPermissionGrantConfiguration(this ModelBuilder modelBuilder, string? schema = "dbo")
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<PermissionGrant>(entity =>
        {
            entity.ToTable(TableName, schema);
            entity.HasKey(e => e.Id);

            // Non-unicode: role and permission names are ASCII identifiers by convention, so a unicode
            // column would double the index width for nothing.
            entity.Property(e => e.Role)
                  .IsRequired()
                  .HasMaxLength(PermissionGrant.RoleMaxLength)
                  .IsUnicode(false);

            entity.Property(e => e.Permission)
                  .IsRequired()
                  .HasMaxLength(PermissionGrant.PermissionMaxLength)
                  .IsUnicode(false);

            entity.Property(e => e.GrantedBy).HasMaxLength(256);

            // Unique because a grant is a set membership, not a log: two rows saying the same role
            // grants the same permission mean nothing extra, and letting them exist would turn
            // "revoke" into a question of how many rows to delete. It is also what lets the store's
            // idempotent grant rely on the database rather than on a read-then-write race.
            entity.HasIndex(e => new { e.Role, e.Permission })
                  .IsUnique()
                  .HasDatabaseName(RolePermissionIndexName);
        });

        return modelBuilder;
    }
}

/// <summary>
/// The model contributor <c>AddStoredPermissionGrants(configuration)</c> registers (ADR-148). Its
/// registration IS the opt-in: the refresh sessions answer the same question from
/// <c>RefreshSessions:Enabled</c>, because that table's workflow runs whether or not this host owns the
/// rows, but stored grants have no such split, and a second configuration flag would be a second way
/// to say the same thing. It maps the table into the one source
/// <c>Authentication:PermissionGrants:DataSourceName</c> names (default <c>Default</c>), so a host that
/// splits its modules across databases gets the table in exactly one of them.
/// </summary>
/// <param name="settings">The bound grant settings, read for the owning source's name.</param>
internal sealed class PermissionGrantModelContributor(IOptions<PermissionGrantSettings> settings) : IModelContributor
{
    /// <inheritdoc />
    public ModelContributorPhase Phase => ModelContributorPhase.AfterEntityPasses;

    /// <inheritdoc />
    public bool AppliesTo(PhysicalDataSource source) =>
        string.Equals(source.Key.Name, settings.Value.DataSourceName, StringComparison.Ordinal);

    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder, DataSource engine) =>
        modelBuilder.ApplyPermissionGrantConfiguration();
}
