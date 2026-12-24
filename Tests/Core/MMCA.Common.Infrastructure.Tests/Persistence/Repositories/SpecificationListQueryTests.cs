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
using MMCA.Common.Shared.DTOs;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Repositories;

/// <summary>
/// The list read (<c>EntityQueryService.GetAllAsync</c>) with a shaped specification, end to end over
/// SQLite through the real query service, pipeline and repository (G3-1). The list path starts from
/// <c>IReadRepository.QueryFor</c>, so the specification's criteria, soft-delete scope and includes
/// apply; the request's sort and paging win when supplied, the specification's ordering is the
/// default only, and the specification's own Skip/Take never pages a list read.
/// </summary>
public sealed class SpecificationListQueryTests : IDisposable
{
    private const string Acme = "acme";
    private const string Globex = "globex";

    private readonly SqliteConnection _connection = TenantTestContext.OpenDatabase();

    public void Dispose() => _connection.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoftDeletedSpec_NoRequestSort_OrdersBySpecAndPagesByRequest(bool withProjector)
    {
        await SeedAsync();
        await using var acme = TenantTestContext.Create(_connection, () => Acme);
        var sut = CreateQueryService(acme, withProjector);

        var result = await sut.GetAllAsync(
            new()
            {
                Specification = new DeletedIncludedNameDescendingSpecification(),
                PageNumber = 2,
                PageSize = 3,
            });

        result.IsSuccess.Should().BeTrue();
        result.Value!.Items.Cast<ThingListDTO>().Select(d => d.Id).Should().Equal(
            [2, 1],
            "page 2 of 3 over Name descending holds keep-2 (soft-deleted, in scope through WithSoftDeleted) and keep-1; the spec's own Take(1) does not page a list read");
        result.Value.PaginationMetadata.TotalItemCount.Should().Be(
            5,
            "the total counts the filtered set before paging: five acme rows, the deleted one included, never globex's");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoftDeletedSpec_RequestSort_WinsOverSpecOrdering(bool withProjector)
    {
        await SeedAsync();
        await using var acme = TenantTestContext.Create(_connection, () => Acme);
        var sut = CreateQueryService(acme, withProjector);

        var result = await sut.GetAllAsync(
            new()
            {
                Specification = new DeletedIncludedNameDescendingSpecification(),
                SortColumn = nameof(TenantThing.Name),
                SortDirection = "asc",
                PageNumber = 1,
                PageSize = 3,
            });

        result.IsSuccess.Should().BeTrue();
        result.Value!.Items.Cast<ThingListDTO>().Select(d => d.Id).Should().Equal(
            [1, 2, 3],
            "the request's sort replaces the spec's default ordering, and the deleted row stays in scope");
        result.Value.PaginationMetadata.TotalItemCount.Should().Be(5);
    }

    [Fact]
    public async Task PlainSpec_KeepsTheSoftDeleteFilter()
    {
        await SeedAsync();
        await using var acme = TenantTestContext.Create(_connection, () => Acme);
        var sut = CreateQueryService(acme, withProjector: false);

        var result = await sut.GetAllAsync(
            new()
            {
                Specification = new InlineSpecification<TenantThing, int>(t => t.Name.StartsWith("keep")),
                PageNumber = 1,
                PageSize = 10,
            });

        result.IsSuccess.Should().BeTrue();
        result.Value!.Items.Cast<ThingListDTO>().Select(d => d.Id).Should().Equal(
            [1, 3, 4, 5],
            "a specification that does not opt into soft-deleted rows keeps the filter, and a paged read with no sort orders by the key tie-break");
    }

    // -- Helpers --

    /// <summary>Five acme rows and one globex row; acme row 2 is then soft-deleted.</summary>
    private async Task SeedAsync()
    {
        await using var system = TenantTestContext.Create(_connection, tenantAccessor: null, allTenantsAccessor: () => true);

        system.Things.AddRange(
            new TenantThing { Id = 1, TenantId = Acme, Name = "keep-1" },
            new TenantThing { Id = 2, TenantId = Acme, Name = "keep-2" },
            new TenantThing { Id = 3, TenantId = Acme, Name = "keep-3" },
            new TenantThing { Id = 4, TenantId = Acme, Name = "keep-4" },
            new TenantThing { Id = 5, TenantId = Acme, Name = "keep-5" },
            new TenantThing { Id = 6, TenantId = Globex, Name = "keep-6" });
        await system.SaveChangesAsync(null);

        var deleted = await system.Things.SingleAsync(t => t.Id == 2);
        deleted.Delete().IsSuccess.Should().BeTrue();
        await system.SaveChangesAsync(null);
    }

    private static EntityQueryService<TenantThing, ThingListDTO, int> CreateQueryService(TenantTestContext context, bool withProjector)
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.GetReadRepository<TenantThing, int>())
            .Returns(new EFReadRepository<TenantThing, int>(context));

        var navigationMetadataProvider = new Mock<INavigationMetadataProvider>();
        navigationMetadataProvider
            .Setup(p => p.BuildIncludes<TenantThing>(It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(new NavigationMetadata());

        var pipeline = new EntityQueryPipeline(new EFQueryableExecutor());

        return withProjector
            ? new EntityQueryService<TenantThing, ThingListDTO, int>(
                unitOfWork.Object, navigationMetadataProvider.Object, pipeline, new ThingMapper(), Mock.Of<INavigationPopulator<TenantThing>>(), new ThingProjector())
            : new EntityQueryService<TenantThing, ThingListDTO, int>(
                unitOfWork.Object, navigationMetadataProvider.Object, pipeline, new ThingMapper(), Mock.Of<INavigationPopulator<TenantThing>>());
    }

    /// <summary>
    /// Every shape choice at once: soft-deleted rows in scope, a default ordering, and a paging
    /// window that the list read must ignore.
    /// </summary>
    private sealed class DeletedIncludedNameDescendingSpecification : QuerySpecification<TenantThing, int>
    {
        public DeletedIncludedNameDescendingSpecification()
        {
            WithSoftDeleted();
            AddOrderBy(t => t.Name, descending: true);
            ApplyPaging(skip: 0, take: 1);
        }

        public override System.Linq.Expressions.Expression<Func<TenantThing, bool>> Criteria => t => t.Name.StartsWith("keep");
    }

    /// <summary>The DTO the list maps rows to.</summary>
    public sealed class ThingListDTO : IBaseDTO<int>
    {
        public required int Id { get; init; }

        public string Name { get; init; } = string.Empty;
    }

    private sealed class ThingMapper : IEntityDTOMapper<TenantThing, ThingListDTO, int>
    {
        public ThingListDTO MapToDTO(TenantThing entity) => new() { Id = entity.Id, Name = entity.Name };

        public IReadOnlyCollection<ThingListDTO> MapToDTOs(IReadOnlyCollection<TenantThing> entityCollection) =>
            [.. entityCollection.Select(MapToDTO)];
    }

    private sealed class ThingProjector : IEntityDTOProjector<TenantThing, ThingListDTO, int>
    {
        public IQueryable<ThingListDTO> ProjectTo(IQueryable<TenantThing> source) =>
            source.Select(t => new ThingListDTO { Id = t.Id, Name = t.Name });
    }
}
