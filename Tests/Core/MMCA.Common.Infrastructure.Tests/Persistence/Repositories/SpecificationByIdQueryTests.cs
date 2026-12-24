using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Repositories;
using MMCA.Common.Infrastructure.Tests.Persistence.Tenancy;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Repositories;

/// <summary>
/// The by-id read (<c>EntityQueryService.GetByIdAsync</c>) with a shaped specification, end to
/// end over SQLite through the real query service, pipeline and repository (G3-1, the by-id half of
/// <see cref="SpecificationListQueryTests"/>). A specification disqualifies the keyed fast path, so the
/// read runs through the pipeline, and that pipeline starts from <c>IReadRepository.QueryFor</c>
/// exactly as the list read does: the specification's soft-delete scope applies on both paths alike.
/// </summary>
public sealed class SpecificationByIdQueryTests : IDisposable
{
    private const string Acme = "acme";

    private readonly SqliteConnection _connection = TenantTestContext.OpenDatabase();

    public void Dispose() => _connection.Dispose();

    [Fact]
    public async Task SoftDeletedSpec_ReadsTheSoftDeletedRowById()
    {
        await SeedAsync();
        await using var acme = TenantTestContext.Create(_connection, () => Acme);
        var sut = CreateQueryService(acme);

        var result = await sut.GetByIdAsync(new() { Id = 2, Specification = new DeletedIncludedSpecification() });

        result.IsSuccess.Should().BeTrue(
            "the specification opted into soft-deleted rows, and the by-id read must honour it as the list read does");
        result.Value.Should().BeOfType<ThingDTO>().Which.Name.Should().Be("keep-2");
    }

    [Fact]
    public async Task PlainSpec_DoesNotReadTheSoftDeletedRowById()
    {
        await SeedAsync();
        await using var acme = TenantTestContext.Create(_connection, () => Acme);
        var sut = CreateQueryService(acme);

        var result = await sut.GetByIdAsync(
            new()
            {
                Id = 2,
                Specification = new InlineSpecification<TenantThing, int>(t => t.Name.StartsWith("keep")),
            });

        result.IsFailure.Should().BeTrue("a specification that does not opt into soft-deleted rows keeps the filter");
        result.Errors.Should().ContainSingle(e => e.Code == Error.NotFound.Code);
    }

    [Fact]
    public async Task SoftDeletedSpec_CriteriaStillApplies()
    {
        await SeedAsync();
        await using var acme = TenantTestContext.Create(_connection, () => Acme);
        var sut = CreateQueryService(acme);

        var result = await sut.GetByIdAsync(new() { Id = 1, Specification = new DeletedIncludedSpecification() });

        result.IsFailure.Should().BeTrue(
            "the specification's criteria (keep-2 only) still scopes the read; widening the soft-delete scope widens nothing else");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheSpecification_DecidesWhetherTheRowIsTracked(bool tracked)
    {
        await SeedAsync();
        await using var acme = TenantTestContext.Create(_connection, () => Acme);
        var sut = CreateQueryService(acme);

        var result = await sut.GetByIdAsync(new() { Id = 2, Specification = new DeletedIncludedSpecification(tracked) });

        result.IsSuccess.Should().BeTrue();
        acme.ChangeTracker.Entries<TenantThing>().Should().HaveCount(tracked ? 1 : 0);
    }

    // -- Helpers --

    /// <summary>Three acme rows; row 2 is then soft-deleted.</summary>
    private async Task SeedAsync()
    {
        await using var system = TenantTestContext.Create(_connection, tenantAccessor: null, allTenantsAccessor: () => true);

        system.Things.AddRange(
            new TenantThing { Id = 1, TenantId = Acme, Name = "keep-1" },
            new TenantThing { Id = 2, TenantId = Acme, Name = "keep-2" },
            new TenantThing { Id = 3, TenantId = Acme, Name = "keep-3" });
        await system.SaveChangesAsync(null);

        var deleted = await system.Things.SingleAsync(t => t.Id == 2);
        deleted.Delete().IsSuccess.Should().BeTrue();
        await system.SaveChangesAsync(null);
    }

    private static EntityQueryService<TenantThing, ThingDTO, int> CreateQueryService(TenantTestContext context)
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.GetReadRepository<TenantThing, int>())
            .Returns(new EFReadRepository<TenantThing, int>(context));

        var navigationMetadataProvider = new Mock<INavigationMetadataProvider>();
        navigationMetadataProvider
            .Setup(p => p.BuildIncludes<TenantThing>(It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(new NavigationMetadata());

        return new EntityQueryService<TenantThing, ThingDTO, int>(
            unitOfWork.Object,
            navigationMetadataProvider.Object,
            new EntityQueryPipeline(new EFQueryableExecutor()),
            new ThingMapper(),
            Mock.Of<INavigationPopulator<TenantThing>>());
    }

    /// <summary>Soft-deleted rows in scope, narrowed by criteria to keep-2.</summary>
    private sealed class DeletedIncludedSpecification : QuerySpecification<TenantThing, int>
    {
        public DeletedIncludedSpecification(bool tracked = false)
        {
            WithSoftDeleted();
            if (tracked)
                WithTracking();
        }

        public override System.Linq.Expressions.Expression<Func<TenantThing, bool>> Criteria => t => t.Name == "keep-2";
    }

    /// <summary>The DTO the service maps rows to.</summary>
    public sealed class ThingDTO : IBaseDTO<int>
    {
        public required int Id { get; init; }

        public string Name { get; init; } = string.Empty;
    }

    private sealed class ThingMapper : IEntityDTOMapper<TenantThing, ThingDTO, int>
    {
        public ThingDTO MapToDTO(TenantThing entity) => new() { Id = entity.Id, Name = entity.Name };

        public IReadOnlyCollection<ThingDTO> MapToDTOs(IReadOnlyCollection<TenantThing> entityCollection) =>
            [.. entityCollection.Select(MapToDTO)];
    }
}
