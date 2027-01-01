using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MMCA.Common.Application.DomainEvents;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;
using MMCA.Common.Infrastructure.Persistence.Inbox;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.Outbox;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts;

public abstract partial class ApplicationDbContext
{
    /// <summary>
    /// Quotes one column name the way <paramref name="engine"/> expects inside a filtered-index
    /// predicate (<see cref="IDataSourceEngine.QuoteColumn"/>): brackets on SQL Server, SQL-standard
    /// double quotes on PostgreSQL and SQLite.
    /// </summary>
    /// <param name="engine">The engine of the model being built.</param>
    /// <param name="column">The column name to quote.</param>
    /// <returns>The quoted identifier.</returns>
    private static string QuoteColumn(DataSource engine, string column) =>
        SoftDeleteFilterSql.QuoteColumn(engine, column);

    /// <summary>
    /// Declares the non-key columns an index carries along (SQL Server <c>INCLUDE</c>, PostgreSQL
    /// <c>INCLUDE</c>). Both providers expose an <c>IncludeProperties</c> extension with the same
    /// signature, so calling it unqualified is ambiguous once both are referenced; the engine of the
    /// model being built picks its own (<see cref="IDataSourceEngine.IncludeColumns"/>).
    /// </summary>
    /// <param name="engine">The engine of the model being built.</param>
    /// <param name="index">The index being configured.</param>
    /// <param name="propertyNames">The names of the columns to include.</param>
    /// <returns>The same index builder, for chaining.</returns>
    /// <remarks>
    /// <para>
    /// Every engine other than PostgreSQL keeps the SQL Server annotation it has always been given,
    /// SQLite included: the SQLite provider ignores it, so the model it produces is unchanged.
    /// </para>
    /// <para>
    /// Deliberately the NON-generic overload, taking property names rather than a selector, so one
    /// helper serves every entity type. The annotation both overloads write is the same list of
    /// column names.
    /// </para>
    /// </remarks>
    private static IndexBuilder IncludeColumns(
        DataSource engine,
        IndexBuilder index,
        params string[] propertyNames) =>
        DataSourceEngines.For(engine).IncludeColumns(index, propertyNames);

    /// <summary>
    /// Configures the <see cref="OutboxMessage"/> entity in the model. Called from
    /// <see cref="OnModelCreating"/> so all relational providers include the outbox table.
    /// Cosmos DB overrides <see cref="OnModelCreating"/> and skips this configuration.
    /// </summary>
    /// <param name="modelBuilder">The model builder to configure.</param>
    /// <param name="engine">
    /// The engine of the model being built. Only the three partial-index predicates below (for
    /// identifier quoting) and the included columns (for the provider annotation) depend on it; the
    /// columns, indexes and index names are the same on every relational engine.
    /// </param>
    private static void ConfigureOutbox(ModelBuilder modelBuilder, DataSource engine) =>
        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            var processedOn = QuoteColumn(engine, nameof(OutboxMessage.ProcessedOn));
            var orderingKey = QuoteColumn(engine, nameof(OutboxMessage.OrderingKey));

            entity.ToTable("OutboxMessages", "dbo");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EventType).IsRequired().HasMaxLength(500).IsUnicode(false);
            entity.Property(e => e.Payload).IsRequired();
            entity.Property(e => e.LastError).HasMaxLength(4000);
            entity.Property(e => e.TraceId).HasMaxLength(64).IsUnicode(false);
            entity.Property(e => e.SpanId).HasMaxLength(64).IsUnicode(false);

            // The explicit dead-letter state (G4-3). Both nullable, so adding them is expand-only
            // (ADR-057); the reason is a short metric-style code, never free text.
            entity.Property(e => e.DeadLetteredOn);
            entity.Property(e => e.DeadLetterReason).HasMaxLength(256).IsUnicode(false);

            // The request's sampling decision (W3C trace flags), nullable so the column is
            // expand-only (ADR-057): a row written before it existed reads as not sampled. tinyint on
            // SQL Server, smallint on PostgreSQL, INTEGER on SQLite. Same on InternalCommands below.
            entity.Property(e => e.TraceFlags);
            entity.Property(e => e.OrderingKey).HasMaxLength(200).IsUnicode(false);

            // The captured ambient context, restored around delivery. Same widths and unicode
            // settings as the InternalCommands columns below: the two hops carry the same five
            // values, and a shape that differed between them would be a migration hazard rather
            // than a design choice. Every column is nullable, so adding them is expand-only
            // (ADR-057) and rows written before they existed keep reading back as "nothing captured".
            entity.Property(e => e.TenantId).HasMaxLength(TenantIdMaxLength).IsUnicode(false);
            entity.Property(e => e.UserRoles).HasMaxLength(512).IsUnicode(false);
            entity.Property(e => e.CorrelationId).HasMaxLength(64).IsUnicode(false);

            // Unbounded (nvarchar(max) on SQL Server) on purpose: permission claims are carried in
            // full, because a truncated list would deny deferred work the inline request was allowed
            // to run. Same mapping on InternalCommands below.
            entity.Property(e => e.UserPermissions);

            // Poll path (OutboxProcessor): pending rows, oldest first. The processor also filters on
            // DeadLetteredOn and LockedUntil, so both ride along as included columns; without them
            // every candidate row the index returns costs a key lookup back into the table.
            IncludeColumns(
                    engine,
                    entity.HasIndex(e => new { e.ProcessedOn, e.OccurredOn }),
                    nameof(OutboxMessage.DeadLetteredOn),
                    nameof(OutboxMessage.LockedUntil))
                  .HasFilter($"{processedOn} IS NULL")
                  .HasDatabaseName("IX_OutboxMessages_Pending");

            // Retention path (OutboxCleanupService): processed rows older than the cutoff. The pending
            // index above deliberately excludes exactly these rows, so without this one the six-hourly
            // sweep scans the largest partition of the table.
            entity.HasIndex(e => e.ProcessedOn)
                  .HasFilter($"{processedOn} IS NOT NULL")
                  .HasDatabaseName("IX_OutboxMessages_Processed");

            // Ordering path (OutboxProcessor's claim predicate): for every keyed row the claim asks
            // whether an EARLIER unprocessed row shares its key, once per candidate row. Without an
            // index seekable by (OrderingKey, OccurredOn) that question is a scan of the pending
            // partition per row. Filtered to keyed pending rows only, so hosts that never declare an
            // ordering key carry an empty index.
            IncludeColumns(
                    engine,
                    entity.HasIndex(e => new { e.OrderingKey, e.OccurredOn }),
                    nameof(OutboxMessage.DeadLetteredOn))
                  .HasFilter($"{orderingKey} IS NOT NULL AND {processedOn} IS NULL")
                  .HasDatabaseName("IX_OutboxMessages_Ordering");
        });

    /// <summary>
    /// Configures the <see cref="InboxMessage"/> entity (consumer-side idempotency). Called from
    /// <see cref="OnModelCreating"/> so all relational providers include the inbox table; Cosmos
    /// overrides <see cref="OnModelCreating"/> and skips this configuration.
    /// </summary>
    private static void ConfigureInbox(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<InboxMessage>(entity =>
        {
            entity.ToTable("InboxMessages", "dbo");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EventType).IsRequired().HasMaxLength(500).IsUnicode(false);

            // The handler half of the key (ADR-021). Defaulted to '' in the database so the migration
            // that adds it backfills every existing row with the legacy value, which reads as "every
            // handler of this message already ran": exactly what a message-wide row meant.
            entity.Property(e => e.Consumer)
                  .IsRequired()
                  .HasMaxLength(InboxConsumerNameAttribute.MaxLength)
                  .IsUnicode(false)
                  .HasDefaultValue(string.Empty);

            // One row per (message, handler). Unique on the pair, never on MessageId alone: a
            // MessageId-only unique index would reject the second handler's row. The leading
            // MessageId column still serves the per-message lookups.
            entity.HasIndex(e => new { e.MessageId, e.Consumer })
                  .IsUnique()
                  .HasDatabaseName("IX_InboxMessages_MessageId_Consumer");

            // Retention path (OutboxCleanupService.PurgeInbox): the unique index above leads with
            // MessageId, so the age-based purge had nothing to seek and scanned the table.
            entity.HasIndex(e => e.ProcessedOn)
                  .HasDatabaseName("IX_InboxMessages_ProcessedOn");
        });

    /// <summary>
    /// Configures the <see cref="InternalCommandMessage"/> entity (the deferred-work job queue).
    /// Mapped into EVERY relational source, exactly like the outbox and for the same reason: a
    /// scheduled row must commit in the same transaction as the aggregate change that asked for it,
    /// and a transaction does not span databases. Ungated, so flipping
    /// <c>InternalCommands:Enabled</c> is never a migration. Cosmos DB never reaches this method (it
    /// overrides <see cref="OnModelCreating"/>).
    /// </summary>
    /// <param name="modelBuilder">The model builder to configure.</param>
    /// <param name="engine">
    /// The engine of the model being built. Only the three partial-index predicates below (for
    /// identifier quoting) and the included columns (for the provider annotation) depend on it; the
    /// columns, indexes and index names are the same on every relational engine (the outbox's
    /// treatment, ADR-113).
    /// </param>
    private static void ConfigureInternalCommands(ModelBuilder modelBuilder, DataSource engine) =>
        modelBuilder.Entity<InternalCommandMessage>(entity =>
        {
            var processedOn = QuoteColumn(engine, nameof(InternalCommandMessage.ProcessedOn));
            var deadLetteredOn = QuoteColumn(engine, nameof(InternalCommandMessage.DeadLetteredOn));

            entity.ToTable("InternalCommands", "dbo");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CommandType).IsRequired().HasMaxLength(500).IsUnicode(false);
            entity.Property(e => e.Payload).IsRequired();
            entity.Property(e => e.LastError).HasMaxLength(4000);
            entity.Property(e => e.CorrelationId).HasMaxLength(64).IsUnicode(false);
            entity.Property(e => e.TraceId).HasMaxLength(64).IsUnicode(false);
            entity.Property(e => e.SpanId).HasMaxLength(64).IsUnicode(false);
            entity.Property(e => e.TraceFlags);
            entity.Property(e => e.UserRoles).HasMaxLength(512).IsUnicode(false);
            entity.Property(e => e.UserPermissions);
            entity.Property(e => e.TenantId).HasMaxLength(TenantIdMaxLength).IsUnicode(false);
            entity.Property(e => e.UiCulture).HasMaxLength(CultureNameMaxLength).IsUnicode(false);

            // Claim path (InternalCommandProcessor): runnable rows, earliest scheduled first. The
            // poll filters on ClaimedUntil and reads Attempts, so both ride along as included columns;
            // without them every candidate row the index returns costs a key lookup back into the
            // table. Filtered to rows that are neither completed nor abandoned, which is the only
            // partition the poll ever reads.
            IncludeColumns(
                    engine,
                    entity.HasIndex(e => e.ScheduledOn),
                    nameof(InternalCommandMessage.Attempts),
                    nameof(InternalCommandMessage.ClaimedUntil))
                  .HasFilter($"{processedOn} IS NULL AND {deadLetteredOn} IS NULL")
                  .HasDatabaseName("IX_InternalCommands_Pending");

            // Retention path (InternalCommandCleanupService): completed rows older than the cutoff.
            // The pending index above deliberately excludes exactly these rows, so without this one
            // the six-hourly sweep scans the largest partition of the table.
            entity.HasIndex(e => e.ProcessedOn)
                  .HasFilter($"{processedOn} IS NOT NULL")
                  .HasDatabaseName("IX_InternalCommands_Processed");

            // Operator path (InternalCommandAdministration) plus the dead-letter retention sweep.
            entity.HasIndex(e => e.DeadLetteredOn)
                  .HasFilter($"{deadLetteredOn} IS NOT NULL")
                  .HasDatabaseName("IX_InternalCommands_DeadLettered");
        });
}
