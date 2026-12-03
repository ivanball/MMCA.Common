using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Shared.ValueObjects;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Conversions;

/// <summary>
/// Tests for <see cref="EnumerationValueConverter{TEnumeration}"/> and its name twin: the packaged replacement for the
/// <c>m =&gt; m.Value, v =&gt; Enumeration&lt;T&gt;.FromValue(v).Value!</c> lambda pair an entity
/// configuration would otherwise hand-roll for every smart enumeration.
/// </summary>
public sealed class EnumerationValueConverterTests
{
    // ── Non-nullable converter ──
    [Fact]
    public void Converter_RoundTrips_MemberThroughItsIntegerValue()
    {
        var converter = new EnumerationValueConverter<Priority>();

        int stored = converter.ConvertToProviderExpression.Compile()(Priority.High);
        var read = converter.ConvertFromProviderExpression.Compile()(stored);

        stored.Should().Be(3, "the column stores the member's stable integer value");
        read.Should().BeSameAs(Priority.High, "the read leg resolves the interned singleton");
    }

    [Fact]
    public void Converter_MapsToAndFromInt_SoTheColumnStaysAPlainIntColumn()
    {
        var converter = new EnumerationValueConverter<Priority>();

        converter.ModelClrType.Should().Be<Priority>();
        converter.ProviderClrType.Should().Be<int>();
    }

    [Fact]
    public void Converter_ReadLeg_ResolvesEveryDeclaredMember()
    {
        var read = new EnumerationValueConverter<Priority>().ConvertFromProviderExpression.Compile();

        read(1).Should().BeSameAs(Priority.Low);
        read(2).Should().BeSameAs(Priority.Normal);
        read(3).Should().BeSameAs(Priority.High);
    }

    [Fact]
    public void Converter_WriteLeg_MatchesTheHandRolledLambdaItReplaces()
    {
        var converter = new EnumerationValueConverter<Priority>();

        converter.ConvertToProviderExpression.Compile()(Priority.Low).Should().Be(HandRolled(Priority.Low));

        static int HandRolled(Priority p) => p.Value;
    }

    // -- PER-107: an unknown stored value throws at the read, naming the value --
    [Fact]
    public void Converter_ReadLeg_UnknownValue_ThrowsNamingTheValue()
    {
        var read = new EnumerationValueConverter<Priority>().ConvertFromProviderExpression.Compile();

        var act = () => read(42);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*'42'*Priority*", "a value no member declares fails at the read, not as a null member later");
    }

    [Fact]
    public async Task Converter_SqliteRead_UnknownStoredValue_Throws()
    {
        await using var context = OptionalPriorityRowContext.Create();
        await context.Database.ExecuteSqlRawAsync(
            "INSERT INTO OptionalPriorityRows (Id, Priority) VALUES (7, 99)",
            TestContext.Current.CancellationToken);

        var act = () => context.Rows.SingleAsync(r => r.Id == 7, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'99'*Priority*");
    }
    // -- Name converter --
    // For a column that already stores the member name as text: adopting a smart enumeration over
    // an existing string column must not turn into a column type change with a data rewrite.
    [Fact]
    public void NameConverter_WritesName()
    {
        var converter = new EnumerationNameValueConverter<Priority>();

        converter.ConvertToProviderExpression.Compile()(Priority.High).Should().Be(
            "High",
            "the column stores the member's canonical name");
    }

    [Fact]
    public void NameConverter_ReadsNameCaseInsensitively()
    {
        var read = new EnumerationNameValueConverter<Priority>().ConvertFromProviderExpression.Compile();

        read("Normal").Should().BeSameAs(Priority.Normal, "the read leg resolves the interned singleton");
        read("normal").Should().BeSameAs(Priority.Normal, "FromName matches case-insensitively");
        read("HIGH").Should().BeSameAs(Priority.High);
    }

    // The int converter's read-leg contract, carried over (PER-107): a non-empty name no member
    // declares throws at the read, naming the value.
    [Fact]
    public void NameConverter_UnknownName_ThrowsNamingTheValue()
    {
        var read = new EnumerationNameValueConverter<Priority>().ConvertFromProviderExpression.Compile();

        var act = () => read("Urgent");

        act.Should().Throw<InvalidOperationException>().WithMessage("*'Urgent'*Priority*");
    }

    // Only a NON-EMPTY unknown value is a verdict about the data: null or empty text (which the write
    // leg never produces) still materializes a null member rather than throwing.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NameConverter_NullOrEmptyText_MaterializesNull(string? text)
    {
        var read = new EnumerationNameValueConverter<Priority>().ConvertFromProviderExpression.Compile();

        read(text!).Should().BeNull("only a non-empty unknown name throws");
    }

    [Fact]
    public void NameConverter_RoundTripsEveryMember()
    {
        var converter = new EnumerationNameValueConverter<Priority>();
        var write = converter.ConvertToProviderExpression.Compile();
        var read = converter.ConvertFromProviderExpression.Compile();

        Enumeration<Priority>.All.Should().HaveCount(3);
        foreach (var member in Enumeration<Priority>.All)
        {
            string stored = write(member);

            stored.Should().Be(member.Name);
            read(stored).Should().BeSameAs(member);
        }
    }

    [Fact]
    public void NameConverter_MapsToAndFromString_SoTheColumnStaysATextColumn()
    {
        var converter = new EnumerationNameValueConverter<Priority>();

        converter.ModelClrType.Should().Be<Priority>();
        converter.ProviderClrType.Should().Be<string>();
    }

    [Fact]
    public async Task NameConverter_SqliteRoundTrip_StoresTheNameAndReadsTheMemberBack()
    {
        await using var context = PriorityRowContext.Create();

        context.Rows.Add(new PriorityRow { Id = 1, Priority = Priority.High });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        context.ChangeTracker.Clear();

        // Read the raw column, bypassing the converter: the stored text is the member name.
        var raw = await context.Database
            .SqlQueryRaw<string>("SELECT Priority AS Value FROM PriorityRows")
            .ToListAsync(TestContext.Current.CancellationToken);
        raw.Should().ContainSingle().Which.Should().Be("High");

        var reloaded = await context.Rows.SingleAsync(r => r.Id == 1, TestContext.Current.CancellationToken);
        reloaded.Priority.Should().BeSameAs(Priority.High);
    }

    // PER-106: the non-nullable int converter alone serves an OPTIONAL enumeration property. EF never
    // hands a null to a converter that does not declare ConvertsNulls, so a NULL column stays a null
    // member on read and a null member stays NULL on write, with no nullable twin.
    [Fact]
    public async Task Converter_SqliteRoundTrip_OptionalPropertyKeepsNullAndReadsTheMemberBack()
    {
        await using var context = OptionalPriorityRowContext.Create();

        context.Rows.Add(new OptionalPriorityRow { Id = 1, Priority = null });
        context.Rows.Add(new OptionalPriorityRow { Id = 2, Priority = Priority.Low });
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        context.ChangeTracker.Clear();

        var raw = await context.Database
            .SqlQueryRaw<int?>("SELECT Priority AS Value FROM OptionalPriorityRows ORDER BY Id")
            .ToListAsync(TestContext.Current.CancellationToken);
        raw.Should().Equal([null, 1], "an absent member is a NULL column, a present one its integer value");

        var reloaded = await context.Rows.OrderBy(r => r.Id).ToListAsync(TestContext.Current.CancellationToken);
        reloaded[0].Priority.Should().BeNull();
        reloaded[1].Priority.Should().BeSameAs(Priority.Low);

        var filtered = await context.Rows.Where(r => r.Priority == null).Select(r => r.Id).ToListAsync(TestContext.Current.CancellationToken);
        filtered.Should().Equal(1);
    }

    private sealed class OptionalPriorityRow
    {
        public int Id { get; set; }

        public Priority? Priority { get; set; }
    }

    /// <summary>A plain SQLite in-memory context holding one OPTIONAL int-converted enumeration column.</summary>
    private sealed class OptionalPriorityRowContext(DbContextOptions<OptionalPriorityRowContext> options) : DbContext(options)
    {
        public DbSet<OptionalPriorityRow> Rows => Set<OptionalPriorityRow>();

        public static OptionalPriorityRowContext Create()
        {
            var options = new DbContextOptionsBuilder<OptionalPriorityRowContext>()
                .UseSqlite("DataSource=:memory:")
                .Options;

            var context = new OptionalPriorityRowContext(options);
            context.Database.OpenConnection();
            context.Database.EnsureCreated();
            return context;
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<OptionalPriorityRow>(entity =>
            {
                entity.ToTable("OptionalPriorityRows");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Id).ValueGeneratedNever();
                // The non-generic HasConversion(ValueConverter) overload: the generic one would
                // compare the converter's non-nullable model type with the property's nullable one.
                entity.Property(e => e.Priority)
                    .HasConversion((ValueConverter)new EnumerationValueConverter<Priority>())
                    .IsRequired(false);
            });
    }

    private sealed class PriorityRow
    {
        public int Id { get; set; }

        public Priority Priority { get; set; } = null!;
    }

    /// <summary>A plain SQLite in-memory context holding one name-converted enumeration column.</summary>
    private sealed class PriorityRowContext(DbContextOptions<PriorityRowContext> options) : DbContext(options)
    {
        public DbSet<PriorityRow> Rows => Set<PriorityRow>();

        public static PriorityRowContext Create()
        {
            var options = new DbContextOptionsBuilder<PriorityRowContext>()
                .UseSqlite("DataSource=:memory:")
                .Options;

            var context = new PriorityRowContext(options);
            context.Database.OpenConnection();
            context.Database.EnsureCreated();
            return context;
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<PriorityRow>(entity =>
            {
                entity.ToTable("PriorityRows");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.Id).ValueGeneratedNever();
                entity.Property(e => e.Priority)
                    .HasConversion(new EnumerationNameValueConverter<Priority>())
                    .HasMaxLength(32)
                    .IsRequired();
            });
    }

    private sealed class Priority : Enumeration<Priority>
    {
        public static readonly Priority Low = new(1, "Low");
        public static readonly Priority Normal = new(2, "Normal");
        public static readonly Priority High = new(3, "High");

        private Priority(int value, string name)
            : base(value, name)
        {
        }
    }
}
