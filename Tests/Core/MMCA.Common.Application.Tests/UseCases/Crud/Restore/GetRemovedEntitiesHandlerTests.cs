using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Crud.Restore;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;
using Moq;

namespace MMCA.Common.Application.Tests.UseCases.Crud.Restore;

/// <summary>
/// The removed-rows read: one query specification, handed to both the count and the list, that
/// lifts the soft-delete filter, admits only removed rows (inside the caller's scope when there is
/// one), orders newest removal first with the id as the tie-break, and pages with a floored page and
/// a clamped size; the result keeps the repository's order and carries each row's removal stamps.
/// </summary>
public sealed class GetRemovedEntitiesHandlerTests
{
    private const string Mine = "mine";
    private const string Theirs = "theirs";

    private static readonly DateTime Removal = new(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);

    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IReadRepository<RestorableTestAggregate, int>> _repository = new();
    private readonly List<ISpecification<RestorableTestAggregate, int>> _counted = [];
    private readonly List<ISpecification<RestorableTestAggregate, int>> _listed = [];
    private IReadOnlyCollection<RestorableTestAggregate> _rows = [];
    private int _count;

    public GetRemovedEntitiesHandlerTests()
    {
        _unitOfWork.Setup(u => u.GetReadRepository<RestorableTestAggregate, int>()).Returns(_repository.Object);
        _repository
            .Setup(r => r.CountAsync(It.IsAny<ISpecification<RestorableTestAggregate, int>>(), It.IsAny<CancellationToken>()))
            .Returns((ISpecification<RestorableTestAggregate, int> specification, CancellationToken _) =>
            {
                _counted.Add(specification);
                return Task.FromResult(_count);
            });
        _repository
            .Setup(r => r.ListAsync(It.IsAny<ISpecification<RestorableTestAggregate, int>>(), It.IsAny<CancellationToken>()))
            .Returns((ISpecification<RestorableTestAggregate, int> specification, CancellationToken _) =>
            {
                _listed.Add(specification);
                return Task.FromResult(_rows);
            });
    }

    [Fact]
    public void MaxPageSize_Is500() =>
        GetRemovedEntitiesHandler<RestorableTestAggregate, RestorableTestDTO, int>.MaxPageSize.Should().Be(500);

    [Fact]
    public async Task HandleAsync_HandsOneSpecificationToCountAndList_ShapedForRemovedRows()
    {
        await HandleAsync(page: 3, pageSize: 20);

        var specification = SingleSpecification();
        specification.IgnoreQueryFilters.Should().BeTrue("removed rows are invisible behind the soft-delete filter");
        specification.AsTracking.Should().BeFalse("the read changes nothing");
        specification.Skip.Should().Be(40);
        specification.Take.Should().Be(20);
    }

    [Fact]
    public async Task HandleAsync_OrdersNewestRemovalFirst_ThenByIdDescending()
    {
        await HandleAsync(page: 1, pageSize: 50);

        var orderBy = SingleSpecification().OrderBy;
        orderBy.Should().HaveCount(2);

        var probe = RestorableTestAggregate.Removed(42, Mine, deletedOn: Removal, deletedBy: 7);

        orderBy[0].Descending.Should().BeTrue();
        orderBy[0].KeySelector.Compile().DynamicInvoke(probe).Should().Be(Removal, "the first key is DeletedOn");
        orderBy[1].Descending.Should().BeTrue();
        orderBy[1].KeySelector.Compile().DynamicInvoke(probe).Should().Be(42, "the tie-break is Id");
    }

    [Fact]
    public async Task HandleAsync_Unscoped_CriteriaAdmitsOnlyRemovedRows()
    {
        await HandleAsync(page: 1, pageSize: 50);

        var criteria = SingleSpecification().Criteria.Compile();
        criteria(RestorableTestAggregate.Removed(1, Mine)).Should().BeTrue();
        criteria(RestorableTestAggregate.Removed(2, Theirs)).Should().BeTrue();
        criteria(RestorableTestAggregate.Active(3, Mine)).Should().BeFalse("an active row is not a removed row");
    }

    [Fact]
    public async Task HandleAsync_Scoped_CriteriaAdmitsOnlyRemovedRowsInsideTheScope()
    {
        _unitOfWork.As<IEntityScopeSource>()
            .Setup(s => s.GetScopeAsync<RestorableTestAggregate, int>(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InlineSpecification<RestorableTestAggregate, int>(e => e.Owner == Mine));

        await HandleAsync(page: 1, pageSize: 50);

        var criteria = SingleSpecification().Criteria.Compile();
        criteria(RestorableTestAggregate.Removed(1, Mine)).Should().BeTrue();
        criteria(RestorableTestAggregate.Removed(2, Theirs)).Should().BeFalse("the scope excludes another owner's removed row");
        criteria(RestorableTestAggregate.Active(3, Mine)).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 0, 1, 1)]
    [InlineData(-4, 10, 1, 10)]
    [InlineData(1, -1, 1, 1)]
    [InlineData(2, 501, 2, 500)]
    [InlineData(1, 1000, 1, 500)]
    public async Task HandleAsync_FloorsThePage_AndClampsThePageSize(int page, int pageSize, int effectivePage, int effectivePageSize)
    {
        _count = 3;

        var result = await HandleAsync(page, pageSize);

        var specification = SingleSpecification();
        specification.Skip.Should().Be((effectivePage - 1) * effectivePageSize);
        specification.Take.Should().Be(effectivePageSize);
        result.IsSuccess.Should().BeTrue();
        result.Value!.PaginationMetadata.CurrentPage.Should().Be(effectivePage);
        result.Value.PaginationMetadata.PageSize.Should().Be(effectivePageSize);
    }

    [Fact]
    public async Task HandleAsync_ReturnsTheMappedRowsInRepositoryOrder_WithTheirRemovalStamps()
    {
        _count = 42;
        _rows =
        [
            RestorableTestAggregate.Removed(3, Mine, deletedOn: Removal.AddHours(2), deletedBy: 11),
            RestorableTestAggregate.Removed(1, Theirs, deletedOn: Removal, deletedBy: null),
            RestorableTestAggregate.Removed(2, Mine, deletedOn: null, deletedBy: null),
        ];

        var result = await HandleAsync(page: 2, pageSize: 3);

        result.IsSuccess.Should().BeTrue();
        var page = result.Value!;
        page.Items.Select(i => i.Item.Id).Should().Equal(3, 1, 2);
        page.Items.Select(i => i.Item.Owner).Should().Equal(Mine, Theirs, Mine);
        page.Items.Select(i => i.DeletedOn).Should().Equal(Removal.AddHours(2), Removal, null);
        page.Items.Select(i => i.DeletedBy).Should().Equal(11, null, null);
        page.PaginationMetadata.Should().Be(new PaginationMetadata(totalItemCount: 42, pageSize: 3, currentPage: 2));
    }

    private Task<Result<PagedCollectionResult<RemovedEntityDTO<RestorableTestDTO>>>> HandleAsync(int page, int pageSize) =>
        new GetRemovedEntitiesHandler<RestorableTestAggregate, RestorableTestDTO, int>(_unitOfWork.Object, new RestorableTestMapper())
            .HandleAsync(
                new GetRemovedEntitiesQuery<RestorableTestAggregate, RestorableTestDTO, int>(page, pageSize),
                TestContext.Current.CancellationToken);

    /// <summary>
    /// The one specification the handler built: counted once, listed once, the same instance both
    /// times, and a <see cref="QuerySpecification{TEntity, TIdentifierType}"/> (it carries a shape).
    /// </summary>
    private QuerySpecification<RestorableTestAggregate, int> SingleSpecification()
    {
        var counted = _counted.Should().ContainSingle("the total is counted once").Subject;
        var listed = _listed.Should().ContainSingle("the page is listed once").Subject;
        listed.Should().BeSameAs(counted, "the count and the page are read through the same specification");
        return listed.Should().BeAssignableTo<QuerySpecification<RestorableTestAggregate, int>>().Subject;
    }
}
