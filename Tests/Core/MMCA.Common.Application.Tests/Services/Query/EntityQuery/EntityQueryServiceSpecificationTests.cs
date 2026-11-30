using System.Linq.Expressions;
using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Shared.DTOs;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Services.Query.EntityQuery;

/// <summary>
/// The list read with a shaped specification on the paths the SQLite end-to-end test
/// (<c>SpecificationListQueryTests</c>) does not drive: the manual-navigation path (a cross-source
/// include), and a request for tracking that the specification did not ask for (G3-1). The list read
/// starts from <see cref="IReadRepository{TEntity, TIdentifierType}.QueryFor"/>; the specification's
/// ordering is the default, the request's sort and paging win.
/// </summary>
public sealed class EntityQueryServiceSpecificationTests
{
    public sealed class Row : AuditableBaseEntity<int>
    {
        public string Name { get; set; } = string.Empty;

        public int Rank { get; set; }
    }

    public sealed class RowDTO : IBaseDTO<int>
    {
        public required int Id { get; init; }

        public string Name { get; set; } = string.Empty;

        public int Rank { get; set; }
    }

    private sealed class RowMapper : IEntityDTOMapper<Row, RowDTO, int>
    {
        public RowDTO MapToDTO(Row entity) => new() { Id = entity.Id, Name = entity.Name, Rank = entity.Rank };

        public IReadOnlyCollection<RowDTO> MapToDTOs(IReadOnlyCollection<Row> entityCollection) => [.. entityCollection.Select(MapToDTO)];
    }

    /// <summary>Rank descending by default, with a Skip/Take the list read must ignore.</summary>
    private sealed class RankDescendingSpecification : QuerySpecification<Row, int>
    {
        public RankDescendingSpecification(bool tracked = false)
        {
            AddInclude("Elsewhere");
            AddOrderBy(r => r.Rank, descending: true);
            ApplyPaging(skip: 3, take: 1);
            WithSoftDeleted();
            if (tracked)
                WithTracking();
        }

        public override Expression<Func<Row, bool>> Criteria => r => r.Rank > 0;
    }

    private static readonly List<Row> Rows =
    [
        new() { Id = 1, Name = "a", Rank = 3 },
        new() { Id = 2, Name = "b", Rank = 5 },
        new() { Id = 3, Name = "c", Rank = 1 },
        new() { Id = 4, Name = "d", Rank = 4 },
        new() { Id = 5, Name = "e", Rank = 0 },
    ];

    private readonly Mock<IReadRepository<Row, int>> _repository = new();
    private readonly List<ISpecification<Row, int>> _scopedBy = [];

    private EntityQueryService<Row, RowDTO, int> CreateSut(bool crossSourceInclude)
    {
        // QueryFor is the repository's job (criteria, soft-delete scope, includes, tracking); the fake
        // applies the criteria and records what it was handed.
        _repository
            .Setup(r => r.QueryFor(It.IsAny<ISpecification<Row, int>>()))
            .Returns((ISpecification<Row, int> specification) =>
            {
                _scopedBy.Add(specification);
                return Rows.AsQueryable().Where(specification.Criteria);
            });

        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.GetReadRepository<Row, int>()).Returns(_repository.Object);

        var metadata = new NavigationMetadata();
        if (crossSourceInclude)
            metadata.AddUnsupported(new NavigationPropertyInfo("Elsewhere", NavigationType.ForeignKey, typeof(Row), typeof(Row)));

        var navigationMetadataProvider = new Mock<INavigationMetadataProvider>();
        navigationMetadataProvider
            .Setup(p => p.BuildIncludes<Row>(It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(metadata);

        return new EntityQueryService<Row, RowDTO, int>(
            unitOfWork.Object,
            navigationMetadataProvider.Object,
            new EntityQueryPipeline(new InMemoryQueryableExecutor()),
            new RowMapper(),
            Mock.Of<INavigationPopulator<Row>>());
    }

    [Fact]
    public async Task ManualNavigationPath_NoRequestSort_OrdersBySpecAndPagesByRequest()
    {
        var sut = CreateSut(crossSourceInclude: true);

        var result = await sut.GetAllAsync(
            includeFKs: true,
            specification: new RankDescendingSpecification(),
            filters: null,
            pageNumber: 1,
            pageSize: 3);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Items.Cast<RowDTO>().Select(d => d.Id).Should().Equal(
            [2, 4, 1],
            "Rank descending is the spec's default order, and the request's page 1 of 3 replaces the spec's Skip(3)/Take(1)");
        result.Value.PaginationMetadata.TotalItemCount.Should().Be(4, "the total is the filtered set (Rank > 0) before paging");
    }

    [Fact]
    public async Task ManualNavigationPath_RequestSort_WinsOverSpecOrdering()
    {
        var sut = CreateSut(crossSourceInclude: true);

        var result = await sut.GetAllAsync(
            includeFKs: true,
            specification: new RankDescendingSpecification(),
            filters: null,
            sortColumn: nameof(RowDTO.Name),
            sortDirection: "asc",
            pageNumber: 2,
            pageSize: 2);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Items.Cast<RowDTO>().Select(d => d.Id).Should().Equal(3, 4);
    }

    [Fact]
    public async Task UnpagedRead_NoRequestSort_StillOrdersBySpec()
    {
        var sut = CreateSut(crossSourceInclude: false);

        var result = await sut.GetAllAsync(specification: new RankDescendingSpecification(), filters: null);

        result.Value!.Items.Cast<RowDTO>().Select(d => d.Id).Should().Equal(
            [2, 4, 1, 3],
            "the spec's ordering applies to an unpaged read too, and its Take(1) still does not");
    }

    [Fact]
    public async Task RequestedTracking_OnAnUntrackedSpec_IsCarriedThroughATrackedViewOfTheSameScope()
    {
        var sut = CreateSut(crossSourceInclude: false);

        await sut.GetAllAsync(specification: new RankDescendingSpecification(), filters: null, asTracking: true);

        var scoped = _scopedBy.Should().ContainSingle().Which.Should().BeAssignableTo<QuerySpecification<Row, int>>().Subject;
        scoped.AsTracking.Should().BeTrue("the request asked for tracking");
        scoped.IgnoreQueryFilters.Should().BeTrue("the soft-delete scope travels with the view");
        scoped.IncludePaths.Should().ContainSingle().Which.Should().Be("Elsewhere");
        scoped.OrderBy.Should().BeEmpty("QueryFor applies no ordering; the default ordering is read from the original spec");
        scoped.Take.Should().BeNull();
    }

    [Fact]
    public async Task TrackedSpec_IsPassedThroughUnchanged()
    {
        var sut = CreateSut(crossSourceInclude: false);
        var specification = new RankDescendingSpecification(tracked: true);

        await sut.GetAllAsync(specification: specification, filters: null, asTracking: true);

        _scopedBy.Should().ContainSingle().Which.Should().BeSameAs(specification);
    }

    [Fact]
    public async Task NoSpecification_NeverCallsQueryFor()
    {
        _repository.SetupGet(r => r.TableNoTracking).Returns(Rows.AsQueryable());
        var sut = CreateSut(crossSourceInclude: false);

        var result = await sut.GetAllAsync(filters: null);

        result.Value!.Items.Should().HaveCount(5);
        _scopedBy.Should().BeEmpty();
    }
}
