using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Repositories;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Tenancy;

/// <summary>
/// End-to-end coverage for the named <c>Tenant</c> global query filter over SQLite: it composes with
/// <c>SoftDelete</c>, it fails closed for an unresolved scope and opens only for a declared
/// all-tenants scope, and one cached model serves two tenants at once with disjoint results.
/// </summary>
public sealed class ApplicationDbContextTenantFilterTests : IDisposable
{
    private const string Acme = "acme";
    private const string Globex = "globex";

    private static readonly string[] SoftDeleteOnly = [ApplicationDbContext.SoftDeleteFilterName];

    private readonly SqliteConnection _connection = TenantTestContext.OpenDatabase();

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task TenantFilter_HidesOtherTenantsRows()
    {
        await SeedAsync();

        await using var acme = TenantTestContext.Create(_connection, () => Acme);

        var visible = await acme.Things.AsNoTracking().Select(t => t.Name).ToListAsync();

        string[] expected = ["acme-live"];
        visible.Should().BeEquivalentTo(expected,
            "the Tenant filter scopes reads to the resolved tenant and SoftDelete removes the deleted row");
    }

    [Fact]
    public async Task TenantFilter_ComposesWithSoftDelete_RatherThanReplacingIt()
    {
        await SeedAsync();

        await using var acme = TenantTestContext.Create(_connection, () => Acme);

        // Dropping ONLY the soft-delete filter: the deleted row comes back, the other tenant's does not.
        var withDeleted = await acme.Things
            .IgnoreQueryFilters(SoftDeleteOnly)
            .AsNoTracking()
            .Select(t => t.Name)
            .ToListAsync();

        string[] expected = ["acme-live", "acme-deleted"];
        withDeleted.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task NullTenant_SeesNoTenantsRows()
    {
        await SeedAsync();

        await using var unresolved = TenantTestContext.Create(_connection, tenantAccessor: null);

        var visible = await unresolved.Things.AsNoTracking().Select(t => t.Name).ToListAsync();

        visible.Should().BeEmpty(
            "an unresolved tenant fails closed: seeing every tenant is an explicit all-tenants scope");
    }

    [Fact]
    public async Task AllTenantsScope_SeesEveryTenantsRows()
    {
        await SeedAsync();

        await using var system = TenantTestContext.Create(
            _connection, tenantAccessor: null, allTenantsAccessor: () => true);

        var visible = await system.Things.AsNoTracking().Select(t => t.Name).ToListAsync();

        string[] expected = ["acme-live", "globex-live"];
        visible.Should().BeEquivalentTo(expected,
            "a processor, seeder or sweep that declared an all-tenants scope sees every tenant's rows");
    }

    [Fact]
    public async Task AllTenantsScope_SharesTheTenantModel()
    {
        await using var system = TenantTestContext.Create(
            _connection, tenantAccessor: null, allTenantsAccessor: () => true);
        await using var acme = TenantTestContext.Create(_connection, () => Acme);

        system.Model.Should().BeSameAs(acme.Model,
            "the all-tenants flag rides in as a query parameter, like the tenant, not as a model per scope");
    }

    // -- The load-bearing one: two tenants, two contexts, ONE compiled model --
    [Fact]
    public async Task TwoTenants_ShareOneCachedModel_AndStillReadDisjointRows()
    {
        await SeedAsync();

        await using var acme = TenantTestContext.Create(_connection, () => Acme);
        await using var globex = TenantTestContext.Create(_connection, () => Globex);

        acme.Model.Should().BeSameAs(globex.Model,
            "the model cache is keyed by (context type, physical source), so the tenant must ride in as a "
            + "query parameter rather than forcing a model per tenant");

        var acmeRows = await acme.Things.AsNoTracking().Select(t => t.Name).ToListAsync();
        var globexRows = await globex.Things.AsNoTracking().Select(t => t.Name).ToListAsync();

        string[] acmeExpected = ["acme-live"];
        string[] globexExpected = ["globex-live"];
        acmeRows.Should().BeEquivalentTo(acmeExpected);
        globexRows.Should().BeEquivalentTo(globexExpected);
        acmeRows.Should().NotIntersectWith(globexRows);
    }

    [Fact]
    public async Task LiveAccessor_IsReadAtQueryTime_NotAtContextCreation()
    {
        await SeedAsync();

        string? tenant = null;
        await using var context = TenantTestContext.Create(_connection, () => tenant);

        // Created with no tenant, exactly as it would be when the context is materialized before the
        // resolving middleware has run.
        (await context.Things.AsNoTracking().CountAsync()).Should().Be(0);

        tenant = Globex;

        var rows = await context.Things.AsNoTracking().Select(t => t.Name).ToListAsync();

        string[] expected = ["globex-live"];
        rows.Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task RepositoryIgnoreQueryFilters_IncludesDeleted_ButKeepsTheTenantFilter()
    {
        await SeedAsync();

        await using var acme = TenantTestContext.Create(_connection, () => Acme);
        var repository = new EFReadRepository<TenantThing, int>(acme);

        var rows = await repository.GetAllAsync([], ignoreQueryFilters: true);

        string[] expected = ["acme-live", "acme-deleted"];
        rows.Select(r => r.Name).Should().BeEquivalentTo(expected,
            "ignoreQueryFilters means 'include soft-deleted', never 'include other tenants'");
    }

    [Fact]
    public async Task NonTenantEntities_AreUnaffected()
    {
        await SeedAsync();

        await using var acme = TenantTestContext.Create(_connection, () => Acme);

        (await acme.PlainThings.AsNoTracking().CountAsync())
            .Should().Be(1, "an entity that never carried ITenantEntity gets no Tenant filter");
    }

    // -- Model shape --
    [Fact]
    public void TenantIdProperty_IsRequiredNonUnicodeAndCapped()
    {
        using var context = TenantTestContext.Create(_connection);

        var property = context.Model.FindEntityType(typeof(TenantThing))!
            .FindProperty(ApplicationDbContext.TenantIdPropertyName)!;

        property.IsNullable.Should().BeFalse();
        property.GetMaxLength().Should().Be(ApplicationDbContext.TenantIdMaxLength);
        property.IsUnicode().Should().BeFalse();
    }

    [Fact]
    public void TenantIdColumn_IsIndexed_CompositeWithIsDeleted_WhenTheEntityIsAlsoSoftDeletable()
    {
        using var context = TenantTestContext.Create(_connection);

        context.Model.FindEntityType(typeof(TenantThing))!
            .GetIndexes()
            .Should().Contain(index =>
                index.Properties.Count == 2
                && index.Properties[0].Name == ApplicationDbContext.TenantIdPropertyName
                && index.Properties[1].Name == nameof(IAuditableEntity.IsDeleted),
                "the two named filters compose with AND, so every read carries "
                + "'TenantId = @tenant AND IsDeleted = 0' and the index must cover both conjuncts");
    }

    [Fact]
    public void TenantIdColumn_IsIndexedAlone_WhenTheEntityIsNotSoftDeletable()
    {
        using var context = TenantTestContext.Create(_connection);

        context.Model.FindEntityType(typeof(TenantOnlyThing))!
            .GetIndexes()
            .Should().ContainSingle(index =>
                index.Properties.Count == 1
                && index.Properties[0].Name == ApplicationDbContext.TenantIdPropertyName,
                "an entity with no soft-delete filter has no second conjunct to cover");
    }

    [Fact]
    public void OwnedTypes_GetNoFilterOfTheirOwn()
    {
        using var context = TenantTestContext.Create(_connection);

        var owned = context.Model.GetEntityTypes().Single(t => t.ClrType == typeof(TenantDetail));

        owned.IsOwned().Should().BeTrue();
        owned.FindDeclaredQueryFilter(ApplicationDbContext.TenantFilterName).Should().BeNull(
            "an owned type is queried through its owner and inherits the owner's filter");
    }

    [Fact]
    public void BothNamedFilters_AreDeclaredOnATenantOwnedAuditableEntity()
    {
        using var context = TenantTestContext.Create(_connection);

        var entityType = context.Model.FindEntityType(typeof(TenantThing))!;

        entityType.FindDeclaredQueryFilter(ApplicationDbContext.TenantFilterName).Should().NotBeNull();
        entityType.FindDeclaredQueryFilter(ApplicationDbContext.SoftDeleteFilterName).Should().NotBeNull();
    }

    /// <summary>
    /// Seeds two tenants from an all-tenants system context: one live row each, plus one
    /// soft-deleted row for the first tenant.
    /// </summary>
    private async Task SeedAsync()
    {
        await using var system = TenantTestContext.Create(_connection, tenantAccessor: null, allTenantsAccessor: () => true);

        var deleted = new TenantThing { Id = 2, TenantId = Acme, Name = "acme-deleted" };

        system.Things.AddRange(
            new TenantThing { Id = 1, TenantId = Acme, Name = "acme-live" },
            deleted,
            new TenantThing { Id = 3, TenantId = Globex, Name = "globex-live" });
        system.PlainThings.Add(new PlainThing { Id = 1, Name = "plain" });
        await system.SaveChangesAsync(null);

        deleted.Delete().IsSuccess.Should().BeTrue();
        await system.SaveChangesAsync(null);
    }
}
