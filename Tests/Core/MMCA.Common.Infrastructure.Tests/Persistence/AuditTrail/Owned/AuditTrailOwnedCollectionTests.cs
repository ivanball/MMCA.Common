using System.Globalization;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Domain.Privacy;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.AuditTrail.Owned;

/// <summary>
/// Items of an owned collection are part of their owner's history: adding, editing and removing one
/// each leave trail rows under the owner's type and key, and count as an update of the owner. Every
/// assertion reads what a real SQLite save committed, through the interceptors production runs.
/// </summary>
public sealed class AuditTrailOwnedCollectionTests : IDisposable
{
    private readonly FakeTimeProvider _clock = AuditTrailTestHarness.CreateTimeProvider();
    private readonly BasketContext _context;

    public AuditTrailOwnedCollectionTests() => _context = BasketContext.Create(_clock);

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task AddedItem_RecordsItsValuesUnderTheOwner()
    {
        var basket = await SaveBasketAsync(1, "A-1");

        basket.Lines.Add(new BasketLine { Sku = "B-2", Quantity = 4 });
        await SaveLaterAsync();

        var rows = await OwnedRowsAsync(basket.Id, "Lines");
        rows.Should().ContainSingle(r => IsColumn(r, "Sku")).Which.Should().Match<AuditTrailEntry>(r => r.OldValue == null && r.NewValue == "B-2");
        rows.Should().ContainSingle(r => IsColumn(r, "Quantity")).Which.NewValue.Should().Be("4");
    }

    [Fact]
    public async Task EditedItem_RecordsTheOldAndTheNewValue()
    {
        var basket = await SaveBasketAsync(1, "A-1", "B-2");

        basket.Lines[1].Quantity = 9;
        await SaveLaterAsync();

        var row = (await OwnedRowsAsync(basket.Id, "Lines")).Should().ContainSingle("only one column of one item changed").Which;
        IsColumn(row, "Quantity").Should().BeTrue();
        row.OldValue.Should().Be("1");
        row.NewValue.Should().Be("9");
        row.ChangedBy.Should().Be(2);
    }

    [Fact]
    public async Task RemovedItem_RecordsTheValuesItHad()
    {
        var basket = await SaveBasketAsync(1, "A-1", "B-2");

        basket.Lines.RemoveAt(1);
        await SaveLaterAsync();

        var rows = await OwnedRowsAsync(basket.Id, "Lines");
        rows.Should().ContainSingle(r => IsColumn(r, "Sku")).Which.Should().Match<AuditTrailEntry>(r => r.OldValue == "B-2" && r.NewValue == null);
        rows.Should().ContainSingle(r => IsColumn(r, "Quantity")).Which.Should().Match<AuditTrailEntry>(r => r.OldValue == "1" && r.NewValue == null);
    }

    [Fact]
    public async Task RemovedItem_OfOneOfTwoLoadedOwners_IsRecordedUnderItsOwnOwner()
    {
        var first = await SaveBasketAsync(1, "A-1");
        var second = await SaveBasketAsync(2, "B-2");

        second.Lines.Clear();
        await SaveLaterAsync();

        (await OwnedRowsAsync(second.Id, "Lines")).Should().Contain(r => IsColumn(r, "Sku") && r.OldValue == "B-2");
        (await OwnedRowsAsync(first.Id, "Lines")).Should().BeEmpty("nothing of the other basket changed");
    }

    [Fact]
    public async Task ItemsOfAPersonalDataCollection_AreRecordedRedacted()
    {
        var basket = await SaveBasketAsync(1);
        basket.Contacts.Add(new BasketContact { Phone = "555-0100" });
        await SaveLaterAsync();

        basket.Contacts.Clear();
        await SaveLaterAsync();

        var rows = await OwnedRowsAsync(basket.Id, "Contacts");
        rows.Should().Contain(r => r.NewValue == PiiRedactor.RedactedToken, "the added contact is recorded");
        rows.Should().Contain(r => r.OldValue == PiiRedactor.RedactedToken, "the removed contact is recorded");
        await NoRowContainsAsync("555-0100");
    }

    [Fact]
    public async Task SensitiveColumnOfAnItem_IsRecordedRedacted()
    {
        var basket = await SaveBasketAsync(1);
        basket.Lines.Add(new BasketLine { Sku = "A-1", Quantity = 1, AccessCode = "plain-access-code" });
        await SaveLaterAsync();

        basket.Lines.Clear();
        await SaveLaterAsync();

        var rows = (await OwnedRowsAsync(basket.Id, "Lines")).Where(r => IsColumn(r, "AccessCode")).ToList();
        rows.Should().Contain(r => r.NewValue == PiiRedactor.RedactedToken).And.Contain(r => r.OldValue == PiiRedactor.RedactedToken);
        await NoRowContainsAsync("plain-access-code");
    }

    [Fact]
    public async Task DeletedOwner_RecordsItsOwnDeleteOnly()
    {
        var basket = await SaveBasketAsync(1, "A-1");

        _context.Baskets.Remove(basket);
        await SaveLaterAsync();

        (await RowsAsync()).Where(r => r.ChangedBy == 2).Should().ContainSingle("the items go with their owner")
            .Which.Operation.Should().Be("Deleted");
    }

    // -- A removed item is an update of its owner --
    [Fact]
    public async Task RemovedItem_StampsTheOwnerAsModified()
    {
        var basket = await SaveBasketAsync(1, "A-1", "B-2");
        var rowVersion = basket.RowVersion.ToArray();

        basket.Lines.RemoveAt(1);
        await SaveLaterAsync();

        var stored = await StoredBasketAsync(basket.Id);
        stored.LastModifiedOn.Should().Be(_clock.GetUtcNow().UtcDateTime);
        stored.LastModifiedBy.Should().Be(2);
        stored.CreatedBy.Should().Be(1);
        stored.RowVersion.Should().NotEqual(rowVersion, "a client holding the old version must see that the basket changed");
        stored.Lines.Select(l => l.Sku).Should().Equal("A-1");
    }

    [Fact]
    public async Task RemovedItem_LeavesAnotherLoadedOwnerUnstamped()
    {
        var basket = await SaveBasketAsync(1, "A-1");
        var other = await SaveBasketAsync(2, "B-2");
        var rowVersion = other.RowVersion.ToArray();

        basket.Lines.Clear();
        await SaveLaterAsync();

        var stored = await StoredBasketAsync(other.Id);
        stored.LastModifiedBy.Should().Be(1);
        stored.RowVersion.Should().Equal(rowVersion);
    }

    private static bool IsColumn(AuditTrailEntry row, string column) =>
        row.PropertyName!.EndsWith("." + column, StringComparison.Ordinal);

    private async Task<Basket> SaveBasketAsync(int id, params string[] skus)
    {
        var basket = new Basket { Id = id, Name = "Basket" };
        basket.Lines.AddRange(skus.Select(sku => new BasketLine { Sku = sku, Quantity = 1 }));
        _context.Baskets.Add(basket);
        await _context.SaveChangesAsync(userId: 1, TestContext.Current.CancellationToken);
        return basket;
    }

    private Task<int> SaveLaterAsync()
    {
        _clock.Advance(TimeSpan.FromMinutes(5));
        return _context.SaveChangesAsync(userId: 2, TestContext.Current.CancellationToken);
    }

    private Task<List<AuditTrailEntry>> RowsAsync() =>
        _context.TrailRows.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);

    /// <summary>The rows an owned collection left under its owner: named after it, as a change of the owner.</summary>
    private async Task<List<AuditTrailEntry>> OwnedRowsAsync(int basketId, string navigation) =>
        [.. (await RowsAsync()).Where(r => IsOwnedRow(r, basketId, navigation))];

    private static bool IsOwnedRow(AuditTrailEntry row, int basketId, string navigation) =>
        row.EntityType == typeof(Basket).FullName
        && row.EntityKey == basketId.ToString(CultureInfo.InvariantCulture)
        && row.Operation == "Modified"
        && row.PropertyName?.StartsWith(navigation, StringComparison.Ordinal) == true;

    private async Task NoRowContainsAsync(string value) =>
        (await RowsAsync()).Should().NotContain(r =>
            (r.OldValue ?? string.Empty).Contains(value, StringComparison.Ordinal)
            || (r.NewValue ?? string.Empty).Contains(value, StringComparison.Ordinal));

    private Task<Basket> StoredBasketAsync(int id) =>
        _context.Baskets.AsNoTracking().SingleAsync(b => b.Id == id, TestContext.Current.CancellationToken);
}

/// <summary>An audited aggregate with owned collections: generated and assigned keys, plain and personal data.</summary>
public sealed class Basket : AuditableAggregateRootEntity<int>, IAuditedEntity
{
    public string Name { get; set; } = string.Empty;

    public List<BasketLine> Lines { get; set; } = [];

    [Pii]
    public List<BasketContact> Contacts { get; set; } = [];

    public List<BasketTag> Tags { get; set; } = [];

    [Pii]
    public List<BasketRecipient> Recipients { get; set; } = [];

    public List<BasketVoucher> Vouchers { get; set; } = [];
}

/// <summary>An owned item, one column of which is a credential.</summary>
public sealed class BasketLine
{
    public string Sku { get; set; } = string.Empty;

    public int Quantity { get; set; }

    [Sensitive]
    public string? AccessCode { get; set; }
}

/// <summary>An owned item of a personal-data collection; it carries no marker of its own.</summary>
public sealed class BasketContact
{
    public string Phone { get; set; } = string.Empty;
}

/// <summary>An owned item whose key the application assigns.</summary>
public sealed class BasketTag
{
    public string Code { get; set; } = string.Empty;

    public string Note { get; set; } = string.Empty;
}

/// <summary>An owned item of a personal-data collection, keyed by the personal value itself.</summary>
public sealed class BasketRecipient
{
    public string Email { get; set; } = string.Empty;

    public string Note { get; set; } = string.Empty;
}

/// <summary>An owned item whose key is a credential.</summary>
public sealed class BasketVoucher
{
    [Sensitive]
    public string Token { get; set; } = string.Empty;

    public string Note { get; set; } = string.Empty;
}

/// <summary>A SQLite context running the real interceptors over <see cref="Basket"/>.</summary>
public sealed class BasketContext : ApplicationDbContext
{
    private BasketContext(DbContextOptions<BasketContext> options, IServiceProvider serviceProvider)
        : base(options, serviceProvider, new NoConfigurationAssemblies(), TestPhysicalDataSources.Sqlite())
    {
    }

    public DbSet<Basket> Baskets => Set<Basket>();

    public DbSet<AuditTrailEntry> TrailRows => Set<AuditTrailEntry>();

    public static BasketContext Create(TimeProvider timeProvider)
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

        var options = new DbContextOptionsBuilder<BasketContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;

        var context = new BasketContext(options, services.BuildServiceProvider());
        context.Database.OpenConnection();
        context.Database.EnsureCreated();
        return context;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<Basket>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.RowVersion).IsConcurrencyToken();
            entity.Ignore(e => e.DomainEvents);

            // A single-column key: SQLite generates no value for one column of a composite key.
            entity.OwnsMany(e => e.Lines, static line =>
            {
                line.Property<int>("LineId");
                line.HasKey("LineId");
            });
            entity.OwnsMany(e => e.Contacts, static contact =>
            {
                contact.Property<int>("ContactId");
                contact.HasKey("ContactId");
            });

            // Assigned keys, unique within their basket only.
            entity.OwnsMany(e => e.Tags, static tag =>
            {
                tag.WithOwner().HasForeignKey("BasketId");
                tag.HasKey("BasketId", nameof(BasketTag.Code));
            });
            entity.OwnsMany(e => e.Recipients, static recipient =>
            {
                recipient.WithOwner().HasForeignKey("BasketId");
                recipient.HasKey("BasketId", nameof(BasketRecipient.Email));
            });
            entity.OwnsMany(e => e.Vouchers, static voucher =>
            {
                voucher.WithOwner().HasForeignKey("BasketId");
                voucher.HasKey("BasketId", nameof(BasketVoucher.Token));
            });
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
