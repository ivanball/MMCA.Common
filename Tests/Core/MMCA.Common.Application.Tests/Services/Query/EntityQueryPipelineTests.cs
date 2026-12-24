using System.Globalization;
using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Application.Tests.Services.Query;

public sealed class EntityQueryPipelineTests
{
    private readonly Mock<IQueryableExecutor> _executorMock = new();
    private readonly EntityQueryPipeline _sut;

    public EntityQueryPipelineTests()
    {
        // A mock answers a default interface member with an empty query of its own, not with the default.
        _executorMock.Setup(e => e.TagWithUseCase(It.IsAny<IQueryable<TestEntity>>()))
            .Returns((IQueryable<TestEntity> query) => query);
        _sut = new EntityQueryPipeline(_executorMock.Object);
    }

    // ── Test entity ──
    private sealed class TestEntity : AuditableBaseEntity<int>
    {
        public string Name { get; init; } = string.Empty;
    }

    // ── Helpers ──
    private static NavigationMetadata EmptyNavigation() => new();

    private static EntityQueryParameters<TestEntity> DefaultParams() =>
        new()
        {
            DTOToEntityPropertyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        };

    private static void AddSupported(NavigationMetadata navigation, NavigationPropertyInfo info) =>
        typeof(NavigationMetadata)
            .GetMethod("AddSupported", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(navigation, [info]);

    // ── One page cap: the pipeline ceiling is the keyset ceiling ──
    [Fact]
    public void MaxUnboundedResultLimit_IsTheKeysetPageCap() =>
        EntityQueryPipeline.MaxUnboundedResultLimit.Should().Be(KeysetPageRequest.MaxPageSize);

    // ── Basic execution ──
    [Fact]
    public async Task ExecuteAsync_NoFiltersNoPagination_ReturnsAllItems()
    {
        var entities = new List<TestEntity>
        {
            new() { Id = 1, Name = "A" },
            new() { Id = 2, Name = "B" },
        };
        var query = entities.AsQueryable();

        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entities);

        var (items, totalCount) = await _sut.ExecuteAsync<TestEntity, int>(
            query,
            EmptyNavigation(),
            DefaultParams(),
            (_, _, _, _, _) => Task.CompletedTask,
            CancellationToken.None);

        items.Should().HaveCount(2);
        totalCount.Should().Be(2);
    }

    [Fact]
    public async Task ExecuteAsync_WithPagination_ReturnsPagedResults()
    {
        var entities = new List<TestEntity>
        {
            new() { Id = 1, Name = "A" },
        };
        var query = entities.AsQueryable();

        _executorMock
            .Setup(e => e.CountAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(10);
        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entities);

        var parameters = new EntityQueryParameters<TestEntity>
        {
            PageNumber = 2,
            PageSize = 5,
            DTOToEntityPropertyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        };

        var (_, totalCount) = await _sut.ExecuteAsync<TestEntity, int>(
            query,
            EmptyNavigation(),
            parameters,
            (_, _, _, _, _) => Task.CompletedTask,
            CancellationToken.None);

        totalCount.Should().Be(10);
    }

    [Fact]
    public async Task ExecuteAsync_WithSupportedIncludes_CallsInclude()
    {
        var entities = new List<TestEntity> { new() { Id = 1, Name = "A" } };
        var query = entities.AsQueryable();

        _executorMock
            .Setup(e => e.Include(It.IsAny<IQueryable<TestEntity>>(), "Name"))
            .Returns(query);
        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entities);

        var navigation = new NavigationMetadata();
        // Use reflection to call internal AddSupported
        var addSupportedMethod = typeof(NavigationMetadata).GetMethod(
            "AddSupported",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        addSupportedMethod.Invoke(navigation, [new NavigationPropertyInfo("Name", NavigationType.ForeignKey, typeof(TestEntity), typeof(string))]);

        await _sut.ExecuteAsync<TestEntity, int>(
            query,
            navigation,
            DefaultParams(),
            (_, _, _, _, _) => Task.CompletedTask,
            CancellationToken.None);

        _executorMock.Verify(e => e.Include(It.IsAny<IQueryable<TestEntity>>(), "Name"), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_WithUnsupportedIncludes_CallsNavigationPopulator()
    {
        var entities = new List<TestEntity> { new() { Id = 1, Name = "A" } };
        var query = entities.AsQueryable();
        var populatorCalled = false;

        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entities);

        var navigation = new NavigationMetadata();
        var addUnsupportedMethod = typeof(NavigationMetadata).GetMethod(
            "AddUnsupported",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        addUnsupportedMethod.Invoke(navigation, [new NavigationPropertyInfo("Name", NavigationType.ForeignKey, typeof(TestEntity), typeof(string))]);

        var (_, totalCount) = await _sut.ExecuteAsync<TestEntity, int>(
            query,
            navigation,
            DefaultParams(),
            (_, _, _, _, _) =>
            {
                populatorCalled = true;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        populatorCalled.Should().BeTrue();
        totalCount.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteAsync_UnsupportedIncludes_WithPagination_CallsCountAsync()
    {
        var entities = new List<TestEntity> { new() { Id = 1, Name = "A" } };
        var query = entities.AsQueryable();

        _executorMock
            .Setup(e => e.CountAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(25);
        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entities);

        var navigation = new NavigationMetadata();
        var addUnsupportedMethod = typeof(NavigationMetadata).GetMethod(
            "AddUnsupported",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        addUnsupportedMethod.Invoke(navigation, [new NavigationPropertyInfo("Name", NavigationType.ForeignKey, typeof(TestEntity), typeof(string))]);

        var parameters = new EntityQueryParameters<TestEntity>
        {
            PageNumber = 1,
            PageSize = 10,
            DTOToEntityPropertyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        };

        var (_, totalCount) = await _sut.ExecuteAsync<TestEntity, int>(
            query,
            navigation,
            parameters,
            (_, _, _, _, _) => Task.CompletedTask,
            CancellationToken.None);

        totalCount.Should().Be(25);
        _executorMock.Verify(e => e.CountAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_UnsupportedIncludes_EmptyResult_DoesNotCallPopulator()
    {
        var query = Array.Empty<TestEntity>().AsQueryable();
        var populatorCalled = false;

        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var navigation = new NavigationMetadata();
        var addUnsupportedMethod = typeof(NavigationMetadata).GetMethod(
            "AddUnsupported",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        addUnsupportedMethod.Invoke(navigation, [new NavigationPropertyInfo("Name", NavigationType.ForeignKey, typeof(TestEntity), typeof(string))]);

        await _sut.ExecuteAsync<TestEntity, int>(
            query,
            navigation,
            DefaultParams(),
            (_, _, _, _, _) =>
            {
                populatorCalled = true;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        populatorCalled.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_NoPagination_CapsResultsAtUnboundedLimit()
    {
        // A caller that omits pagination must not trigger an unbounded materialization (rubric §12).
        var entities = Enumerable.Range(1, EntityQueryPipeline.MaxUnboundedResultLimit + 50)
            .Select(i => new TestEntity { Id = i, Name = string.Create(CultureInfo.InvariantCulture, $"E{i}") })
            .ToList();
        var query = entities.AsQueryable();

        // Materialize the ACTUAL query so the pipeline's Take() is honored.
        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .Returns<IQueryable<TestEntity>, CancellationToken>((q, _) => Task.FromResult(q.ToList()));
        _executorMock
            .Setup(e => e.CountAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .Returns<IQueryable<TestEntity>, CancellationToken>((q, _) => Task.FromResult(q.Count()));

        var (items, totalCount) = await _sut.ExecuteAsync<TestEntity, int>(
            query,
            EmptyNavigation(),
            DefaultParams(),
            (_, _, _, _, _) => Task.CompletedTask,
            CancellationToken.None);

        items.Should().HaveCount(EntityQueryPipeline.MaxUnboundedResultLimit);
        totalCount.Should().Be(
            entities.Count,
            "the cap bounds what is materialized, not what the total is; reporting the cap told callers the set was exactly that size");
    }

    [Fact]
    public async Task ExecuteAsync_NoPagination_BelowTheCap_DoesNotIssueACountQuery()
    {
        // The extra round trip is only warranted when the materialized count could be truncated.
        var entities = Enumerable.Range(1, 5)
            .Select(i => new TestEntity { Id = i, Name = string.Create(CultureInfo.InvariantCulture, $"E{i}") })
            .ToList();

        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .Returns<IQueryable<TestEntity>, CancellationToken>((q, _) => Task.FromResult(q.ToList()));

        var (items, totalCount) = await _sut.ExecuteAsync<TestEntity, int>(
            entities.AsQueryable(),
            EmptyNavigation(),
            DefaultParams(),
            (_, _, _, _, _) => Task.CompletedTask,
            CancellationToken.None);

        items.Should().HaveCount(5);
        totalCount.Should().Be(5);
        _executorMock.Verify(
            e => e.CountAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_PageNumberNearIntMaxValue_ReturnsAnEmptyPageInsteadOfOverflowing()
    {
        // pageSize * (pageNumber - 1) overflowed a 32-bit offset and surfaced as a 500.
        var entities = Enumerable.Range(1, 5)
            .Select(i => new TestEntity { Id = i, Name = string.Create(CultureInfo.InvariantCulture, $"E{i}") })
            .ToList();

        _executorMock
            .Setup(e => e.CountAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entities.Count);
        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .Returns<IQueryable<TestEntity>, CancellationToken>((q, _) => Task.FromResult(q.ToList()));

        var parameters = new EntityQueryParameters<TestEntity>
        {
            DTOToEntityPropertyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            PageNumber = int.MaxValue,
            PageSize = 10,
        };

        var act = async () => await _sut.ExecuteAsync<TestEntity, int>(
            entities.AsQueryable(),
            EmptyNavigation(),
            parameters,
            (_, _, _, _, _) => Task.CompletedTask,
            CancellationToken.None);

        var assertion = await act.Should().NotThrowAsync();
        var (items, totalCount) = assertion.Subject;
        items.Should().BeEmpty();
        totalCount.Should().Be(entities.Count, "the total is unaffected by an out-of-range page");
    }

    [Fact]
    public async Task ExecuteAsync_WithOversizedPageSize_ClampsToUnboundedLimit()
    {
        // Defense in depth (rubric §12): a direct caller that bypasses the API boundary and requests an
        // oversized page must still be capped at the framework ceiling rather than materialize the lot.
        var entities = Enumerable.Range(1, EntityQueryPipeline.MaxUnboundedResultLimit + 50)
            .Select(i => new TestEntity { Id = i, Name = string.Create(CultureInfo.InvariantCulture, $"E{i}") })
            .ToList();
        var query = entities.AsQueryable();

        _executorMock
            .Setup(e => e.CountAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entities.Count);
        // Materialize the ACTUAL query so the pipeline's Take() is honored.
        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .Returns<IQueryable<TestEntity>, CancellationToken>((q, _) => Task.FromResult(q.ToList()));

        var parameters = new EntityQueryParameters<TestEntity>
        {
            PageNumber = 1,
            PageSize = EntityQueryPipeline.MaxUnboundedResultLimit + 500,
            DTOToEntityPropertyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        };

        var (items, _) = await _sut.ExecuteAsync<TestEntity, int>(
            query,
            EmptyNavigation(),
            parameters,
            (_, _, _, _, _) => Task.CompletedTask,
            CancellationToken.None);

        items.Should().HaveCount(EntityQueryPipeline.MaxUnboundedResultLimit);
    }

    [Fact]
    public async Task ExecuteAsync_WithCriteria_FiltersResults()
    {
        var entities = new List<TestEntity>
        {
            new() { Id = 1, Name = "Alpha" },
            new() { Id = 2, Name = "Beta" },
        };
        var query = entities.AsQueryable();

        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .Returns<IQueryable<TestEntity>, CancellationToken>((q, _) => Task.FromResult(q.ToList()));

        var parameters = new EntityQueryParameters<TestEntity>
        {
            Criteria = e => e.Name == "Alpha",
            DTOToEntityPropertyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        };

        var (items, _) = await _sut.ExecuteAsync<TestEntity, int>(
            query,
            EmptyNavigation(),
            parameters,
            (_, _, _, _, _) => Task.CompletedTask,
            CancellationToken.None);

        items.Should().HaveCount(1);
        items.First().Name.Should().Be("Alpha");
    }

    // ── Split-query for collection includes (R24/§8) ──
    [Fact]
    public async Task ExecuteAsync_WithChildCollectionInclude_LeavesTheSplitDecisionToInclude()
    {
        // A collection-Include must use split-query so Skip/Take pagination doesn't truncate child rows.
        // The pipeline no longer decides that itself: the executor's Include applies the one shared
        // heuristic (pinned against the real EF executor by SplitQueryHeuristicTests).
        var entities = new List<TestEntity> { new() { Id = 1, Name = "A" } };
        var query = entities.AsQueryable();

        _executorMock.Setup(e => e.Include(It.IsAny<IQueryable<TestEntity>>(), "Children")).Returns(query);
        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entities);

        var navigation = new NavigationMetadata();
        AddSupported(navigation, new NavigationPropertyInfo("Children", NavigationType.ChildCollection, typeof(TestEntity), typeof(string)));

        await _sut.ExecuteAsync<TestEntity, int>(
            query, navigation, DefaultParams(), (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);

        _executorMock.Verify(e => e.Include(It.IsAny<IQueryable<TestEntity>>(), "Children"), Times.Once);
        _executorMock.Verify(e => e.AsSplitQuery(It.IsAny<IQueryable<TestEntity>>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_WithOnlyForeignKeyIncludes_DoesNotCallAsSplitQuery()
    {
        var entities = new List<TestEntity> { new() { Id = 1, Name = "A" } };
        var query = entities.AsQueryable();

        _executorMock.Setup(e => e.Include(It.IsAny<IQueryable<TestEntity>>(), "Parent")).Returns(query);
        _executorMock
            .Setup(e => e.ToListAsync(It.IsAny<IQueryable<TestEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(entities);

        var navigation = new NavigationMetadata();
        AddSupported(navigation, new NavigationPropertyInfo("Parent", NavigationType.ForeignKey, typeof(TestEntity), typeof(string)));

        await _sut.ExecuteAsync<TestEntity, int>(
            query, navigation, DefaultParams(), (_, _, _, _, _) => Task.CompletedTask, CancellationToken.None);

        _executorMock.Verify(e => e.AsSplitQuery(It.IsAny<IQueryable<TestEntity>>()), Times.Never);
    }
}
