using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;

namespace MMCA.Common.Infrastructure.Persistence.Auth;

/// <summary>
/// Maps the <see cref="RefreshSession"/> table into a consumer's model.
/// <para>
/// <b>Opt-in, unlike the outbox.</b> The outbox is cross-cutting infrastructure and is configured on
/// <c>ApplicationDbContext</c> itself, so every relational source gets the table. Refresh sessions are
/// Identity-module data: exactly one database owns them, and mapping them everywhere would put an
/// empty <c>RefreshSessions</c> table in the migrations of every other module's database.
/// <see cref="RefreshSessionModelContributor"/> calls this only for the context whose source is named
/// by <c>RefreshSessions:DataSourceName</c>, and only while <c>RefreshSessions:Enabled</c> is true; a
/// host with its own context class can call it from its own <c>OnModelCreating</c> instead.
/// </para>
/// </summary>
public static class RefreshSessionModelBuilderExtensions
{
    /// <summary>The table name the configuration maps to.</summary>
    public const string TableName = "RefreshSessions";

    /// <summary>The unique index over the token hash, the reuse-detection lookup path.</summary>
    public const string TokenHashIndexName = "IX_RefreshSessions_TokenHash";

    /// <summary>The per-user index backing the family revocation and the session cap.</summary>
    public const string UserIndexName = "IX_RefreshSessions_UserId";

    /// <summary>The <c>(ExpiresAt)</c> index serving the retention sweep's never-revoked leg.</summary>
    public const string ExpiresAtIndexName = "IX_RefreshSessions_ExpiresAt";

    /// <summary>The <c>(RevokedAt)</c> index serving the retention sweep's revoked leg.</summary>
    public const string RevokedAtIndexName = "IX_RefreshSessions_RevokedAt";

    /// <summary>The <c>(UserId, SignInId, CreatedAt)</c> index backing the sign-in history.</summary>
    public const string SignInIndexName = "IX_RefreshSessions_UserId_SignInId";

    /// <summary>
    /// Configures <see cref="RefreshSession"/> on the given model. Call it from the Identity
    /// database's context (after <c>base.OnModelCreating(modelBuilder)</c>).
    /// </summary>
    /// <param name="modelBuilder">The model builder to configure.</param>
    /// <param name="schema">Table schema; defaults to <c>dbo</c>, matching the framework's own tables.</param>
    /// <returns>The same model builder, for chaining.</returns>
    public static ModelBuilder ApplyRefreshSessionConfiguration(this ModelBuilder modelBuilder, string? schema = "dbo")
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<RefreshSession>(entity =>
        {
            entity.ToTable(TableName, schema);
            entity.HasKey(e => e.Id);

            // Fixed-width non-unicode: the value is always a 64-character hex digest, so a unicode
            // or variable-width column would double the index it has to fit in for nothing.
            entity.Property(e => e.TokenHash)
                  .IsRequired()
                  .HasMaxLength(RefreshSession.TokenHashLength)
                  .IsUnicode(false)
                  .IsFixedLength();

            entity.Property(e => e.ReplacedByTokenHash)
                  .HasMaxLength(RefreshSession.TokenHashLength)
                  .IsUnicode(false)
                  .IsFixedLength();

            entity.Property(e => e.ReasonRevoked).HasMaxLength(RefreshSession.ReasonRevokedMaxLength).IsUnicode(false);
            entity.Property(e => e.IpAddress).HasMaxLength(RefreshSession.IpAddressMaxLength).IsUnicode(false);
            entity.Property(e => e.UserAgent).HasMaxLength(RefreshSession.UserAgentMaxLength);

            // Device metadata a native client reports for its session. The machine identifiers (the
            // per-install id, platform, form factor, physical/virtual) are non-unicode; the model,
            // manufacturer and owner-chosen device name are free text, so unicode.
            entity.Property(e => e.DeviceId).HasMaxLength(RefreshSession.DeviceFieldMaxLength).IsUnicode(false);
            entity.Property(e => e.DeviceName).HasMaxLength(RefreshSession.DeviceFieldMaxLength);
            entity.Property(e => e.DeviceModel).HasMaxLength(RefreshSession.DeviceFieldMaxLength);
            entity.Property(e => e.DeviceManufacturer).HasMaxLength(RefreshSession.DeviceFieldMaxLength);
            entity.Property(e => e.DevicePlatform).HasMaxLength(RefreshSession.DeviceFieldMaxLength).IsUnicode(false);
            entity.Property(e => e.DeviceFormFactor).HasMaxLength(RefreshSession.DeviceFieldMaxLength).IsUnicode(false);
            entity.Property(e => e.DeviceType).HasMaxLength(RefreshSession.DeviceFieldMaxLength).IsUnicode(false);

            // Validation path: every refresh presents a token and is answered by exactly one row.
            // Unique because a hash collision across users would let one account's token be validated
            // against another's session, and because it makes a double-insert of the same token a
            // database error rather than an ambiguity the reuse check has to resolve.
            entity.HasIndex(e => e.TokenHash)
                  .IsUnique()
                  .HasDatabaseName(TokenHashIndexName);

            // Family path: "every live session for this user", asked on the cap check, on reuse
            // detection and on sign-out-everywhere. Without it each of those scans the table.
            entity.HasIndex(e => new { e.UserId, e.RevokedAt })
                  .HasDatabaseName(UserIndexName);

            // Sign-in history path: a user's rows grouped by the sign-in they belong to. CreatedAt is the
            // trailing key so the history's MIN/MAX per sign-in and the lookup of each sign-in's newest
            // row are answered from the index alone, never by visiting every row of a long rotation
            // chain. SignInId is a nullable Guid left to each engine's own Guid mapping
            // (uniqueidentifier, uuid, TEXT), and the index declares no filter or INCLUDE list, so one
            // configuration serves every relational engine. Rows written before the column existed
            // hold null.
            entity.Property(e => e.SignInId);
            entity.HasIndex(e => new { e.UserId, e.SignInId, e.CreatedAt })
                  .HasDatabaseName(SignInIndexName);

            // Retention path (RefreshSessionCleanupService): a row is past retention when it was
            // revoked before the cutoff, or never revoked and expired before it. Neither index above
            // leads with either column, so without these the six-hourly sweep re-scans the whole
            // table for every batch on every replica (the outbox and audit-trail sweeps have their
            // own retention index for the same reason). One plain single-column index per leg, no
            // filter or INCLUDE list, so one configuration serves every relational engine and each
            // OR branch of the predicate can seek its own index.
            entity.HasIndex(e => e.ExpiresAt)
                  .HasDatabaseName(ExpiresAtIndexName);

            entity.HasIndex(e => e.RevokedAt)
                  .HasDatabaseName(RevokedAtIndexName);
        });

        return modelBuilder;
    }
}

/// <summary>
/// The model contributor <c>AddInfrastructure</c> registers beside the <c>RefreshSessions</c> settings
/// and the session store (ADR-148). Two conditions: <c>RefreshSessions:Enabled</c> keeps the model of a
/// host that never opted in byte-identical, so an existing consumer sees no migration until it asks for
/// one, and the source condition keeps the table in exactly ONE database, the one
/// <c>RefreshSessions:DataSourceName</c> names (default <c>Default</c>): sessions are Identity-module
/// data, not per-source infrastructure like the outbox. The contributor is the consumer path because
/// ADR-006 leaves consumers no context class to override, and the session entity is not an
/// <c>AuditableBaseEntity</c>, so the module entity-configuration mechanism never reaches it.
/// </summary>
/// <param name="settings">The bound <c>RefreshSessions</c> settings.</param>
internal sealed class RefreshSessionModelContributor(IOptions<RefreshSessionSettings> settings) : IModelContributor
{
    /// <inheritdoc />
    public ModelContributorPhase Phase => ModelContributorPhase.AfterEntityPasses;

    /// <inheritdoc />
    public bool AppliesTo(PhysicalDataSource source) =>
        settings.Value.Enabled
        && string.Equals(source.Key.Name, settings.Value.DataSourceName, StringComparison.Ordinal);

    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder, DataSource engine) =>
        modelBuilder.ApplyRefreshSessionConfiguration();
}
