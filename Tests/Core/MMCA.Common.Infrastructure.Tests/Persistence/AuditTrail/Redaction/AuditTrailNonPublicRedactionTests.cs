using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Domain.Privacy;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.AuditTrail.Redaction;

/// <summary>
/// A marker protects a mapped property whatever its visibility: an internal or private column marked
/// <see cref="SensitiveAttribute"/> or <see cref="PiiAttribute"/> reaches the trail as the redaction
/// token, on the entity, on its base class and on an owned type.
/// </summary>
public sealed class AuditTrailNonPublicRedactionTests : IDisposable
{
    private readonly HiddenSecretContext _context = HiddenSecretContext.Create(AuditTrailTestHarness.CreateTimeProvider());

    public void Dispose() => _context.Dispose();

    [Theory]
    [InlineData(nameof(HiddenSecretThing.ApiKey))]
    [InlineData(nameof(HiddenSecretThing.NationalId))]
    [InlineData("Pin")]
    [InlineData("Detail.Phone")]
    public async Task MarkedNonPublicProperty_IsRecordedRedacted(string property)
    {
        var thing = new HiddenSecretThing { Name = "First", ApiKey = "plain-old", NationalId = "plain-old", Detail = new HiddenDetail { Phone = "plain-old" } };
        thing.SetPin("plain-old");
        _context.Things.Add(thing);
        await _context.SaveChangesAsync(userId: 1, TestContext.Current.CancellationToken);

        thing.ApiKey = "plain-new";
        thing.NationalId = "plain-new";
        thing.Detail.Phone = "plain-new";
        thing.SetPin("plain-new");
        await _context.SaveChangesAsync(userId: 2, TestContext.Current.CancellationToken);

        var row = (await RowsAsync()).Should().ContainSingle(r => r.PropertyName == property, "the change itself is recorded").Which;
        row.OldValue.Should().Be(PiiRedactor.RedactedToken);
        row.NewValue.Should().Be(PiiRedactor.RedactedToken);
    }

    [Fact]
    public async Task UnmarkedNonPublicProperty_RecordsItsValues()
    {
        var thing = new HiddenSecretThing { Name = "First", Note = "before" };
        _context.Things.Add(thing);
        await _context.SaveChangesAsync(userId: 1, TestContext.Current.CancellationToken);

        thing.Note = "after";
        await _context.SaveChangesAsync(userId: 2, TestContext.Current.CancellationToken);

        var row = (await RowsAsync()).Should().ContainSingle(r => r.PropertyName == nameof(HiddenSecretThing.Note)).Which;
        row.OldValue.Should().Be("before");
        row.NewValue.Should().Be("after");
    }

    private Task<List<AuditTrailEntry>> RowsAsync() =>
        _context.TrailRows.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
}

/// <summary>A base class holding a private credential.</summary>
public abstract class HiddenPinThing
{
    [Sensitive]
    private string Pin { get; set; } = string.Empty;

    public void SetPin(string pin) => Pin = pin;

    public bool HasPin() => Pin.Length > 0;
}

/// <summary>An audited entity none of whose marked properties is public.</summary>
public sealed class HiddenSecretThing : HiddenPinThing, IAuditedEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public HiddenDetail Detail { get; set; } = new();

    [Sensitive]
    internal string ApiKey { get; set; } = string.Empty;

    [Pii]
    internal string NationalId { get; set; } = string.Empty;

    internal string Note { get; set; } = string.Empty;
}

/// <summary>An owned type whose only personal data is not public.</summary>
public sealed class HiddenDetail
{
    [Pii]
    internal string Phone { get; set; } = string.Empty;
}

/// <summary>A SQLite context running the real interceptors over <see cref="HiddenSecretThing"/>.</summary>
public sealed class HiddenSecretContext : ApplicationDbContext
{
    private HiddenSecretContext(DbContextOptions<HiddenSecretContext> options, IServiceProvider serviceProvider)
        : base(options, serviceProvider, new NoConfigurationAssemblies(), TestPhysicalDataSources.Sqlite())
    {
    }

    public DbSet<HiddenSecretThing> Things => Set<HiddenSecretThing>();

    public DbSet<AuditTrailEntry> TrailRows => Set<AuditTrailEntry>();

    public static HiddenSecretContext Create(TimeProvider timeProvider)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new AuditSaveChangesInterceptor(timeProvider));
        services.AddSingleton(_ => new DomainEventSaveChangesInterceptor(
            Mock.Of<IDomainEventDispatcher>(),
            NullLogger<DomainEventSaveChangesInterceptor>.Instance,
            Mock.Of<IOutboxSignal>(),
            timeProvider: TimeProvider.System));
        services.AddSingleton<IEntityDataSourceRegistry>(new EmptyEntityDataSourceRegistry());
        services.AddSingleton(new AuditTrailSaveChangesInterceptor(timeProvider));

        var options = new DbContextOptionsBuilder<HiddenSecretContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;

        var context = new HiddenSecretContext(options, services.BuildServiceProvider());
        context.Database.OpenConnection();
        context.Database.EnsureCreated();
        return context;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<HiddenSecretThing>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.ApiKey);
            entity.Property(e => e.NationalId);
            entity.Property(e => e.Note);
            entity.Property<string>("Pin");
            entity.OwnsOne(e => e.Detail, static detail => detail.Property(d => d.Phone));
        });

        // SQLite-portable copy of the production mapping (the AuditTrailTestContext one).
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
        });
    }
}
