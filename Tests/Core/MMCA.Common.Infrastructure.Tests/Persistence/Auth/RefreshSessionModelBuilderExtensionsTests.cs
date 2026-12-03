using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Infrastructure.Persistence.Auth;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Auth;

/// <summary>
/// The opt-in refresh-session mapping, asserted against a built model rather than by reading the
/// configuration: the table is the one a consumer's migration generates, so its column set, the
/// unique token-hash index and the per-user index are a contract, and a computed member accidentally
/// becoming a column would only surface as a migration diff in a downstream repo.
/// </summary>
public sealed class RefreshSessionModelBuilderExtensionsTests
{
    /// <summary>A schema other than the default, to prove the parameter reaches the mapping.</summary>
    private const string CustomSchema = "identity";

    [Fact]
    public void ApplyRefreshSessionConfiguration_MapsTheTableKeyedOnItsId()
    {
        using var context = new RefreshSessionOnlyContext();

        var entity = context.Model.FindEntityType(typeof(RefreshSession));

        entity.Should().NotBeNull();
        entity!.GetTableName().Should().Be(RefreshSessionModelBuilderExtensions.TableName);
        entity.FindPrimaryKey()!.Properties.Should().ContainSingle(p => p.Name == nameof(RefreshSession.Id));
    }

    // The exact column set a consumer's generated migration will create. Computed members
    // (IsRevoked, IsActiveAt) must NOT appear: they are answers about the row, not columns in it.
    [Fact]
    public void ApplyRefreshSessionConfiguration_MapsExactlyTheStoredColumns()
    {
        using var context = new RefreshSessionOnlyContext();

        var columns = context.Model.FindEntityType(typeof(RefreshSession))!
            .GetProperties()
            .Select(p => p.Name);

        columns.Should().BeEquivalentTo(
            nameof(RefreshSession.Id),
            nameof(RefreshSession.UserId),
            nameof(RefreshSession.TokenHash),
            nameof(RefreshSession.CreatedAt),
            nameof(RefreshSession.ExpiresAt),
            nameof(RefreshSession.RevokedAt),
            nameof(RefreshSession.ReplacedByTokenHash),
            nameof(RefreshSession.ReasonRevoked),
            nameof(RefreshSession.IpAddress),
            nameof(RefreshSession.UserAgent),
            nameof(RefreshSession.SignInId),
            nameof(RefreshSession.DeviceId),
            nameof(RefreshSession.DeviceName),
            nameof(RefreshSession.DeviceModel),
            nameof(RefreshSession.DeviceManufacturer),
            nameof(RefreshSession.DevicePlatform),
            nameof(RefreshSession.DeviceFormFactor),
            nameof(RefreshSession.DeviceType));
    }

    // The device columns a native client fills (RecordDevice): one width for all seven, non-unicode for
    // the machine identifiers and unicode for the free text a person or vendor chose.
    [Theory]
    [InlineData(nameof(RefreshSession.DeviceId), false)]
    [InlineData(nameof(RefreshSession.DevicePlatform), false)]
    [InlineData(nameof(RefreshSession.DeviceFormFactor), false)]
    [InlineData(nameof(RefreshSession.DeviceType), false)]
    [InlineData(nameof(RefreshSession.DeviceName), true)]
    [InlineData(nameof(RefreshSession.DeviceModel), true)]
    [InlineData(nameof(RefreshSession.DeviceManufacturer), true)]
    public void ApplyRefreshSessionConfiguration_MapsEachDeviceColumnOptionalAtTheDeviceWidth(string column, bool unicode)
    {
        using var context = new RefreshSessionOnlyContext();

        var property = context.Model.FindEntityType(typeof(RefreshSession))!.FindProperty(column)!;

        property.IsNullable.Should().BeTrue("a browser session reports no device");
        property.GetMaxLength().Should().Be(RefreshSession.DeviceFieldMaxLength);
        (property.IsUnicode() ?? true).Should().Be(unicode);
    }
    [Fact]
    public void ApplyRefreshSessionConfiguration_MakesTheTokenHashAFixedWidthNonUnicodeRequiredColumn()
    {
        using var context = new RefreshSessionOnlyContext();

        var tokenHash = context.Model.FindEntityType(typeof(RefreshSession))!
            .FindProperty(nameof(RefreshSession.TokenHash))!;

        tokenHash.IsNullable.Should().BeFalse();
        tokenHash.GetMaxLength().Should().Be(RefreshSession.TokenHashLength);
        tokenHash.IsUnicode().Should().BeFalse();
        tokenHash.IsFixedLength().Should().BeTrue();
    }

    [Fact]
    public void ApplyRefreshSessionConfiguration_IndexesTheTokenHashUniquely()
    {
        using var context = new RefreshSessionOnlyContext();

        var index = context.Model.FindEntityType(typeof(RefreshSession))!
            .GetIndexes()
            .Single(i => i.Properties.Count == 1 && i.Properties[0].Name == nameof(RefreshSession.TokenHash));

        index.IsUnique.Should().BeTrue("two sessions sharing a hash would validate one user's token against another's session");
        index.GetDatabaseName().Should().Be(RefreshSessionModelBuilderExtensions.TokenHashIndexName);
    }

    [Fact]
    public void ApplyRefreshSessionConfiguration_IndexesTheFamilyLookup()
    {
        using var context = new RefreshSessionOnlyContext();

        var index = context.Model.FindEntityType(typeof(RefreshSession))!
            .GetIndexes()
            .Single(i => i.GetDatabaseName() == RefreshSessionModelBuilderExtensions.UserIndexName);

        index.Properties.Select(p => p.Name).Should().Equal(nameof(RefreshSession.UserId), nameof(RefreshSession.RevokedAt));
    }

    // T13 sign-in history: the nullable SignInId column and its (UserId, SignInId) index, asserted on
    // every relational engine the configuration serves. Cosmos DB never maps the table (its context
    // overrides OnModelCreating, so no model contributor runs there; see IModelContributor).
    [Fact]
    public void ApplyRefreshSessionConfiguration_MapsSignInIdAsANullableColumn_OnSqlServer() =>
        AssertSignInMapping(new RefreshSessionOnlyContext(), "uniqueidentifier");

    [Fact]
    public void ApplyRefreshSessionConfiguration_MapsSignInIdAsANullableColumn_OnPostgreSql() =>
        AssertSignInMapping(new PostgreSqlContext(), "uuid");

    [Fact]
    public void ApplyRefreshSessionConfiguration_MapsSignInIdAsANullableColumn_OnSqlite() =>
        AssertSignInMapping(new SqliteContext(), "TEXT");

    [Fact]
    public void ApplyRefreshSessionConfiguration_SignInIndexDeclaresNoEngineSpecificFilterOrInclude()
    {
        using var context = new PostgreSqlContext();

        var index = context.Model.FindEntityType(typeof(RefreshSession))!
            .GetIndexes()
            .Single(i => i.GetDatabaseName() == RefreshSessionModelBuilderExtensions.SignInIndexName);

        index.GetFilter().Should().BeNull();
        index.IsUnique.Should().BeFalse("every row of one sign-in shares its SignInId");
        index.GetAnnotations().Should().NotContain(a => a.Name.Contains("Include", StringComparison.Ordinal));
    }

    private static void AssertSignInMapping(DbContext context, string expectedStoreType)
    {
        using (context)
        {
            var entity = context.Model.FindEntityType(typeof(RefreshSession))!;
            var signInId = entity.FindProperty(nameof(RefreshSession.SignInId))!;

            signInId.IsNullable.Should().BeTrue("rows written before the column existed hold null; no data rewrite");
            signInId.GetColumnType().Should().Be(expectedStoreType);

            var index = entity.GetIndexes()
                .Single(i => i.GetDatabaseName() == RefreshSessionModelBuilderExtensions.SignInIndexName);
            index.Properties.Select(p => p.Name).Should().Equal(
                nameof(RefreshSession.UserId),
                nameof(RefreshSession.SignInId),
                nameof(RefreshSession.CreatedAt));
        }
    }

    // PER-103: the retention sweep's predicate (revoked before the cutoff, or never revoked and
    // expired before it) gets one plain single-column index per leg, on every relational engine.
    [Theory]
    [InlineData(nameof(RefreshSession.ExpiresAt), RefreshSessionModelBuilderExtensions.ExpiresAtIndexName)]
    [InlineData(nameof(RefreshSession.RevokedAt), RefreshSessionModelBuilderExtensions.RevokedAtIndexName)]
    public void ApplyRefreshSessionConfiguration_IndexesEachLegOfTheRetentionSweep(string column, string indexName)
    {
        foreach (var context in new DbContext[] { new RefreshSessionOnlyContext(), new PostgreSqlContext(), new SqliteContext() })
        {
            using (context)
            {
                var index = context.Model.FindEntityType(typeof(RefreshSession))!
                    .GetIndexes()
                    .Single(i => i.GetDatabaseName() == indexName);

                index.Properties.Select(p => p.Name).Should().Equal(column);
                index.IsUnique.Should().BeFalse();
                index.GetFilter().Should().BeNull("one configuration serves every relational engine");
            }
        }
    }

    [Fact]
    public void ApplyRefreshSessionConfiguration_HonorsACustomSchema()
    {
        using var context = new CustomSchemaContext();

        context.Model.FindEntityType(typeof(RefreshSession))!.GetSchema().Should().Be(CustomSchema);
    }

    /// <summary>
    /// A bare context that maps nothing but the session table, so the assertions see exactly what the
    /// extension configures. Never connects: model building needs no server.
    /// </summary>
    /// <remarks>
    /// The schema is baked into the TYPE rather than passed in, and each schema gets its own type,
    /// because EF caches a built model per context type for the life of the process: one type taking
    /// a schema argument would hand every case whichever model was built first, so the custom-schema
    /// assertion would pass or fail by test order (it did, on CI, where the order differs).
    /// </remarks>
    private abstract class SessionOnlyContextBase(string? schema) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseSqlServer("Server=(local);Database=model-only;Trusted_Connection=True;");

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.ApplyRefreshSessionConfiguration(schema);
    }

    private sealed class RefreshSessionOnlyContext() : SessionOnlyContextBase("dbo");

    private sealed class CustomSchemaContext() : SessionOnlyContextBase(CustomSchema);

    private sealed class PostgreSqlContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseNpgsql("Host=localhost;Database=model-only;Username=app");

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.ApplyRefreshSessionConfiguration();
    }

    private sealed class SqliteContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseSqlite("Data Source=:memory:");

        // SQLite has no schemas; the engine context passes none.
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.ApplyRefreshSessionConfiguration(schema: null);
    }
}
