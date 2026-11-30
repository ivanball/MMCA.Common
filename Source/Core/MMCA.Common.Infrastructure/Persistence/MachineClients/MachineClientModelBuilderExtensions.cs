using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.MachineClients;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth.MachineClients;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Persistence.MachineClients;

/// <summary>
/// Maps the <see cref="MachineClient"/> table into a consumer's model (ADR-140). Applied by
/// <see cref="MachineClientModelContributor"/> to the one context whose source is named by
/// <c>MachineClients:DataSourceName</c>, and only while <c>MachineClients:Enabled</c> is true, so a host
/// that never opts in keeps a byte-identical model (the passkey precedent).
/// </summary>
public static class MachineClientModelBuilderExtensions
{
    /// <summary>The table name the configuration maps to.</summary>
    public const string TableName = "MachineClients";

    /// <summary>The unique index on the service account (one client per service account).</summary>
    public const string ServiceAccountIndexName = "IX_MachineClients_ServiceAccountUserId";

    /// <summary>
    /// Configures <see cref="MachineClient"/> on the given model. Call it BEFORE the soft-delete,
    /// tenant and concurrency-token passes run, so the client is treated like any other auditable
    /// entity (<c>ApplicationDbContext</c> does).
    /// </summary>
    /// <param name="modelBuilder">The model builder to configure.</param>
    /// <param name="schema">Table schema; defaults to <c>dbo</c>, matching the framework's own tables.</param>
    /// <returns>The same model builder, for chaining.</returns>
    public static ModelBuilder ApplyMachineClientConfiguration(this ModelBuilder modelBuilder, string? schema = "dbo")
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<MachineClient>(entity =>
        {
            entity.ToTable(TableName, schema);
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();

            entity.Property(e => e.Name).IsRequired().HasMaxLength(MachineClient.NameMaxLength);
            entity.Property(e => e.PrimarySecretHash).IsRequired().HasMaxLength(MachineClientSecret.HashByteLength);
            entity.Property(e => e.SecondarySecretHash).HasMaxLength(MachineClientSecret.HashByteLength);
            entity.Property(e => e.SecretExpiresOn);
            entity.Property(e => e.RevokedOn);
            entity.Property(e => e.LastUsedOn);

            entity.Ignore(e => e.IsRevoked);

            // One client per service account: the account's role is the client's whole authority.
            entity.HasIndex(e => e.ServiceAccountUserId).IsUnique().HasDatabaseName(ServiceAccountIndexName);
        });

        return modelBuilder;
    }
}

/// <summary>
/// The model contributor <c>AddMachineClients</c> registers (ADR-148): the <c>MachineClients</c> table
/// belongs in a model only while <c>MachineClients:Enabled</c> is true AND the context targets the
/// source <c>MachineClients:DataSourceName</c> names, so a host that registers the feature without
/// enabling it, or a database other than the owning one, sees no migration.
/// <para>
/// Before the entity passes: a client is an auditable entity, so the soft-delete filter and the
/// concurrency token must see it.
/// </para>
/// </summary>
/// <param name="settings">The bound <c>MachineClients</c> settings.</param>
internal sealed class MachineClientModelContributor(IOptions<MachineClientSettings> settings) : IModelContributor
{
    /// <inheritdoc />
    public ModelContributorPhase Phase => ModelContributorPhase.BeforeEntityPasses;

    /// <inheritdoc />
    public bool AppliesTo(PhysicalDataSource source) =>
        settings.Value.Enabled
        && string.Equals(source.Key.Name, settings.Value.DataSourceName, StringComparison.Ordinal);

    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder, DataSource engine) =>
        modelBuilder.ApplyMachineClientConfiguration();
}
