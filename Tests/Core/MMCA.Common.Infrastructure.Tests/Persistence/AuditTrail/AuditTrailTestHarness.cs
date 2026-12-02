using System.Data.Common;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Encryption;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.AuditTrail;

/// <summary>
/// Shared scaffolding for the audit-trail tests: an in-memory SQLite
/// <see cref="ApplicationDbContext"/> mapping an opted-in entity, an entity that never opted in,
/// and the trail table itself (the OutboxCleanupServiceTests / SchedulerTestHarness pattern).
/// The production gate that decides whether the table is in the model at all is covered separately
/// by <c>AuditTrailModelGateTests</c>, so this harness maps it unconditionally.
/// </summary>
internal static class AuditTrailTestHarness
{
    /// <summary>Epoch for every audit-trail test, passed explicitly so captured timestamps read plainly.</summary>
    public static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The <see cref="Epoch"/> as the UTC <see cref="DateTime"/> the interceptor records.</summary>
    public static DateTime EpochUtc => Epoch.UtcDateTime;

    public static FakeTimeProvider CreateTimeProvider() => new(Epoch);
}

/// <summary>An entity that opted in to the change trail, including one personal-data property.</summary>
public sealed class AuditedThing : IAuditedEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    [Pii]
    public string Email { get; set; } = string.Empty;

    public int Quantity { get; set; }

    /// <summary>An optional owned value object (the Address shape of an owned type).</summary>
    public ThingAddress? Address { get; set; }
}

/// <summary>An owned value object mapped onto its owners row.</summary>
/// <param name="City">The one column the owned type carries.</param>
public sealed record ThingAddress(string City);

/// <summary>
/// An opted-in aggregate with the production shape: audit stamps and an application-stamped
/// <c>RowVersion</c> (SQLite is client-stamped), plus a byte-array column that is a real change.
/// </summary>
public sealed class AuditedAggregateThing : AuditableAggregateRootEntity<int>, IAuditedEntity
{
    public string Name { get; set; } = string.Empty;

    public byte[] Hash { get; set; } = [];
}

/// <summary>An unmapped base that marks a personal-data property.</summary>
public abstract class PiiBaseThing
{
    [Pii]
    public virtual string Email { get; set; } = string.Empty;
}

/// <summary>An opted-in entity that overrides the base's personal-data property without repeating the marker.</summary>
public sealed class OverridingPiiThing : PiiBaseThing, IAuditedEntity
{
    public int Id { get; set; }

    public override string Email { get; set; } = string.Empty;
}

/// <summary>
/// An opted-in account entity implementing <see cref="IAuthUser"/> the way an Identity module's
/// <c>User</c> does: the credential members carry no marker of any kind.
/// </summary>
public sealed class CredentialUser : IAuditedEntity, IAuthUser
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public byte[] PasswordHash { get; set; } = [];

    public byte[] PasswordSalt { get; set; } = [];
}

/// <summary>An opted-in entity (not an <see cref="IAuthUser"/>) carrying a non-personal secret.</summary>
public sealed class SensitiveThing : IAuditedEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    [Sensitive]
    public string ApiKey { get; set; } = string.Empty;
}

/// <summary>
/// An opted-in entity whose secret column is encrypted at rest and carries no marker: the converter
/// alone must keep the decrypted value out of the trail.
/// </summary>
public sealed class EncryptedThing : IAuditedEntity
{
    public int Id { get; set; }

    public string SocialSecurityNumber { get; set; } = string.Empty;
}

/// <summary>An entity that never opted in; nothing it does may reach the trail.</summary>
public sealed class PlainThing
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

/// <summary>An opted-in entity with a composite, application-assigned key.</summary>
public sealed class CompositeKeyThing : IAuditedEntity
{
    public int PartA { get; set; }

    public string PartB { get; set; } = string.Empty;

    public string Note { get; set; } = string.Empty;
}

/// <summary>
/// A context that runs the real interceptor pipeline (audit stamps, domain events, then the change
/// trail) over SQLite, so the trail rows a test asserts on are the rows production would write.
/// </summary>
public sealed class AuditTrailTestContext : ApplicationDbContext
{
    private AuditTrailTestContext(DbContextOptions<AuditTrailTestContext> options, IServiceProvider serviceProvider)
        : base(options, serviceProvider, new NullAssemblyProvider(), TestPhysicalDataSources.Sqlite())
    {
    }

    public DbSet<AuditedThing> AuditedThings => Set<AuditedThing>();

    public DbSet<AuditedAggregateThing> AuditedAggregateThings => Set<AuditedAggregateThing>();

    public DbSet<OverridingPiiThing> OverridingPiiThings => Set<OverridingPiiThing>();

    public DbSet<PlainThing> PlainThings => Set<PlainThing>();

    public DbSet<CredentialUser> CredentialUsers => Set<CredentialUser>();

    public DbSet<SensitiveThing> SensitiveThings => Set<SensitiveThing>();

    public DbSet<EncryptedThing> EncryptedThings => Set<EncryptedThing>();

    public DbSet<CompositeKeyThing> CompositeKeyThings => Set<CompositeKeyThing>();

    public DbSet<AuditTrailEntry> TrailRows => Set<AuditTrailEntry>();

    /// <summary>When set, the next save aborts after the trail has staged its rows.</summary>
    public bool FailNextSave { get; set; }

    /// <summary>
    /// When set, the next save fails once AFTER the insert and the trail's key fix-up ran but before
    /// anything committed, then the flag clears itself (a transient fault the strategy may retry).
    /// </summary>
    public bool FailOnceAfterInsert { get; set; }

    /// <summary>Whether a transaction was open when the last save reached <c>SavedChanges</c>.</summary>
    public bool? TransactionOpenAtSavedChanges { get; private set; }

    /// <summary>The text of every command sent to the database, in order.</summary>
    public List<string> Commands { get; } = [];

    /// <summary>
    /// Creates the harness context. Omitting the interceptor reproduces a host that never called
    /// <c>AddAuditTrail</c>: <c>ApplicationDbContext</c> resolves it with <c>GetService</c> and must
    /// silently record nothing.
    /// </summary>
    /// <param name="timeProvider">The capture clock.</param>
    /// <param name="registerInterceptor">Whether the host called <c>AddAuditTrail</c>.</param>
    /// <param name="retrying">
    /// Run under a retrying execution strategy that retries the simulated transient fault, the shape
    /// SQL Server's <c>EnableRetryOnFailure</c> gives production (it also refuses a user transaction
    /// opened outside the strategy).
    /// </param>
    public static AuditTrailTestContext Create(TimeProvider timeProvider, bool registerInterceptor = true, bool retrying = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new AuditSaveChangesInterceptor(timeProvider));
        services.AddSingleton(_ =>
        {
            var dispatcher = new Mock<IDomainEventDispatcher>();
            var logger = new Mock<ILogger<DomainEventSaveChangesInterceptor>>();
            var outboxSignal = new Mock<IOutboxSignal>();
            return new DomainEventSaveChangesInterceptor(dispatcher.Object, logger.Object, outboxSignal.Object, timeProvider: TimeProvider.System);
        });
        services.AddSingleton<IEntityDataSourceRegistry>(new EmptyEntityDataSourceRegistry());

        if (registerInterceptor)
        {
            services.AddSingleton(new AuditTrailSaveChangesInterceptor(timeProvider));
        }

        var options = new DbContextOptionsBuilder<AuditTrailTestContext>()
            .UseSqlite("DataSource=:memory:", sqlite =>
            {
                if (retrying)
                {
                    sqlite.ExecutionStrategy(dependencies => new SimulatedFaultRetryingStrategy(dependencies));
                }
            })
            .Options;

        var context = new AuditTrailTestContext(options, services.BuildServiceProvider());
        context.Database.OpenConnection();
        context.Database.EnsureCreated();
        return context;
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        // base registers the audit, domain-event and trail interceptors; appending after it means
        // this one runs last, so the trail rows are already staged when it throws.
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.AddInterceptors(new FailingSaveInterceptor(this), new CommandRecorder(this));
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<AuditedThing>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.OwnsOne(e => e.Address);
        });

        modelBuilder.Entity<AuditedAggregateThing>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.RowVersion).IsConcurrencyToken();
            entity.Ignore(e => e.DomainEvents);
        });

        modelBuilder.Entity<OverridingPiiThing>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
        });

        modelBuilder.Entity<PlainThing>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<CredentialUser>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
        });

        modelBuilder.Entity<SensitiveThing>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
        });

        modelBuilder.Entity<EncryptedThing>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.SocialSecurityNumber)
                .HasConversion(new EncryptedStringConverter(EncryptedStringConverter.GenerateKey()));
        });

        modelBuilder.Entity<CompositeKeyThing>(entity => entity.HasKey(e => new { e.PartA, e.PartB }));

        // SQLite-portable copy of the production mapping: no schema, no filtered indexes.
        modelBuilder.Entity<AuditTrailEntry>(entity =>
        {
            entity.ToTable("AuditTrailEntries");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EntityType).IsRequired().HasMaxLength(256);
            entity.Property(e => e.EntityKey).IsRequired().HasMaxLength(128);
            entity.Property(e => e.PropertyName).HasMaxLength(128);
            entity.Property(e => e.Operation).IsRequired().HasMaxLength(16);
            entity.Property(e => e.CorrelationId).HasMaxLength(64);
            entity.Property(e => e.TenantId).HasMaxLength(64);
            entity.HasIndex(e => new { e.EntityType, e.EntityKey, e.ChangedOn });
        });
    }

    /// <summary>
    /// Aborts the save after the trail interceptor has staged its rows, reproducing the state an
    /// execution-strategy retry starts from: rows tracked as Added and <c>SavedChanges</c> never
    /// reached.
    /// </summary>
    private sealed class FailingSaveInterceptor(AuditTrailTestContext owner) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (owner.FailNextSave)
                throw new DbUpdateException("Simulated transient save failure.");

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            AfterInsert();
            return base.SavedChangesAsync(eventData, result, cancellationToken);
        }

        public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        {
            AfterInsert();
            return base.SavedChanges(eventData, result);
        }

        // Runs after the trail interceptor's SavedChanges (registration order), so the fix-up has
        // already been issued when this throws.
        private void AfterInsert()
        {
            owner.TransactionOpenAtSavedChanges = owner.Database.CurrentTransaction is not null;

            if (owner.FailOnceAfterInsert)
            {
                owner.FailOnceAfterInsert = false;
                throw new DbUpdateException(SimulatedFaultRetryingStrategy.TransientMessage);
            }
        }
    }

    /// <summary>Records the text of every command, so a test can count statements.</summary>
    private sealed class CommandRecorder(AuditTrailTestContext owner) : DbCommandInterceptor
    {
        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            owner.Commands.Add(command.CommandText);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            owner.Commands.Add(command.CommandText);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            owner.Commands.Add(command.CommandText);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            owner.Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// A retrying strategy (RetriesOnFailure is true, so EF refuses a user transaction opened outside
    /// it) that retries only the harness's simulated transient fault, with no delay.
    /// </summary>
    private sealed class SimulatedFaultRetryingStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.FromMilliseconds(1))
    {
        public const string TransientMessage = "Simulated transient fault after the insert.";

        protected override bool ShouldRetryOn(Exception exception) =>
            exception is DbUpdateException update && string.Equals(update.Message, TransientMessage, StringComparison.Ordinal);

        protected override TimeSpan? GetNextDelay(Exception lastException) =>
            base.GetNextDelay(lastException) is null ? null : TimeSpan.Zero;
    }

    private sealed class NullAssemblyProvider : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<Assembly> GetConfigurationAssemblies() => [];
    }
}
