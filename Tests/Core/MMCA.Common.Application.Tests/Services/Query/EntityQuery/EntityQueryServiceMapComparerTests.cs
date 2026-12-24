using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Services.Query.EntityQuery;

/// <summary>
/// A DTOToEntityPropertyMap override built with the default (case-sensitive) comparer must still
/// match client names case-insensitively, as the field contract, validation and the entity
/// fallback already do (G18-5). Otherwise "fullname" misses the map and falls through to an
/// entity property of the same name, which may be one EF ignores.
/// </summary>
public sealed class EntityQueryServiceMapComparerTests
{
    public sealed class MapEntity : AuditableBaseEntity<int>
    {
        public string Name { get; set; } = string.Empty;

        public string SortKey { get; set; } = string.Empty;
    }

    public sealed class MapEntityDTO : IBaseDTO<int>
    {
        public required int Id { get; init; }

        public string Name { get; set; } = string.Empty;
    }

    private sealed class MapEntityDTOMapper : IEntityDTOMapper<MapEntity, MapEntityDTO, int>
    {
        public MapEntityDTO MapToDTO(MapEntity entity) => new() { Id = entity.Id, Name = entity.Name };
    }

    private sealed class MappedService(
        IUnitOfWork unitOfWork,
        INavigationMetadataProvider navigationMetadataProvider,
        IEntityQueryPipeline queryPipeline,
        IEntityDTOMapper<MapEntity, MapEntityDTO, int> dtoMapper,
        INavigationPopulator<MapEntity> navigationPopulator,
        IReadOnlyDictionary<string, string> map)
        : EntityQueryService<MapEntity, MapEntityDTO, int>(unitOfWork, navigationMetadataProvider, queryPipeline, dtoMapper, navigationPopulator)
    {
        protected override IReadOnlyDictionary<string, string> DTOToEntityPropertyMap => map;
    }

    // Name order (A, B, C) is the reverse of SortKey order (3, 2, 1), so a test can tell which
    // property a sort actually used.
    private static List<MapEntity> Rows() =>
    [
        new MapEntity { Id = 1, Name = "A", SortKey = "3" },
        new MapEntity { Id = 2, Name = "B", SortKey = "2" },
        new MapEntity { Id = 3, Name = "C", SortKey = "1" },
    ];

    private static MappedService CreateSut(
        IReadOnlyDictionary<string, string> map,
        IEntityQueryPipeline? pipeline = null,
        Mock<IReadRepository<MapEntity, int>>? repository = null)
    {
        var data = Rows();
        repository ??= new Mock<IReadRepository<MapEntity, int>>();
        repository.Setup(r => r.Table).Returns(data.AsQueryable());
        repository.Setup(r => r.TableNoTracking).Returns(data.AsQueryable());

        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(x => x.GetReadRepository<MapEntity, int>()).Returns(repository.Object);

        var navigationMetadataProvider = new Mock<INavigationMetadataProvider>();
        navigationMetadataProvider
            .Setup(p => p.BuildIncludes<MapEntity>(It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(new NavigationMetadata());

        return new MappedService(
            unitOfWork.Object,
            navigationMetadataProvider.Object,
            pipeline ?? new EntityQueryPipeline(new InMemoryQueryableExecutor()),
            new MapEntityDTOMapper(),
            Mock.Of<INavigationPopulator<MapEntity>>(),
            map);
    }

    private static IReadOnlyList<int> Ids(Result<PagedCollectionResult<object>> result)
        => [.. result.Value!.Items.Cast<MapEntityDTO>().Select(d => d.Id)];

    [Theory]
    [InlineData("Name")]
    [InlineData("name")]
    [InlineData("NAME")]
    public async Task GetAllAsync_DefaultComparerMap_KeyThatIsAlsoAnEntityProperty_SortsByTheMappedPath(string sortColumn)
    {
        // The ADC speaker shape: the map key is also an entity property name. A case-sensitive
        // miss would sort by the entity property (Name) instead of the mapped path (SortKey).
        var sut = CreateSut(new Dictionary<string, string> { [nameof(MapEntityDTO.Name)] = nameof(MapEntity.SortKey) });

        var result = await sut.GetAllAsync(new() { SortColumn = sortColumn, SortDirection = "asc" });

        result.IsSuccess.Should().BeTrue();
        Ids(result).Should().Equal(3, 2, 1);
    }

    [Fact]
    public async Task GetAllAsync_DefaultComparerMap_KeyOnlyInTheMap_PassesValidationInAnyCase()
    {
        // "displayname" is neither a DTO nor an entity property: only a case-insensitive map
        // lookup makes it sortable, so a case-sensitive miss returned a validation failure.
        var sut = CreateSut(new Dictionary<string, string> { ["DisplayName"] = nameof(MapEntity.SortKey) });

        var result = await sut.GetAllAsync(new() { SortColumn = "displayname", SortDirection = "asc" });

        result.IsSuccess.Should().BeTrue();
        Ids(result).Should().Equal(3, 2, 1);
    }

    [Fact]
    public async Task GetAllAsync_DefaultComparerMap_LowercaseFilterKey_FiltersByTheMappedPath()
    {
        var sut = CreateSut(new Dictionary<string, string> { ["DisplayName"] = nameof(MapEntity.SortKey) });

        var result = await sut.GetAllAsync(
            new()
            {
                Filters = new Dictionary<string, (string, string)> { ["displayname"] = ("EQUALS", "2") },
            });

        result.IsSuccess.Should().BeTrue();
        Ids(result).Should().Equal(2);
    }

    [Fact]
    public async Task GetPageByCursorAsync_DefaultComparerMap_LowercaseSortColumn_RewritesToTheMappedPath()
    {
        var repository = new Mock<IReadRepository<MapEntity, int>>();
        KeysetPageRequest? seen = null;
        repository
            .Setup(r => r.GetPageByCursorAsync(
                It.IsAny<KeysetPageRequest>(),
                It.IsAny<ISpecification<MapEntity, int>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<KeysetPageRequest, ISpecification<MapEntity, int>?, CancellationToken>((request, _, _) => seen = request)
            .ReturnsAsync(Result.Success(new KeysetCollectionResult<MapEntity>([], nextCursor: null)));
        var sut = CreateSut(
            new Dictionary<string, string> { ["DisplayName"] = nameof(MapEntity.SortKey) },
            repository: repository);

        var result = await sut.GetPageByCursorAsync(new KeysetPageRequest(10, "displayname"));

        result.IsSuccess.Should().BeTrue();
        seen.Should().NotBeNull();
        seen!.SortColumn.Should().Be(nameof(MapEntity.SortKey));
    }

    [Fact]
    public async Task GetAllAsync_CaseInsensitiveMap_ReachesThePipelineAsTheSameInstance()
    {
        // An override already built with OrdinalIgnoreCase needs no copy.
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["DisplayName"] = nameof(MapEntity.SortKey) };
        var pipeline = new CapturingPipeline();
        var sut = CreateSut(map, pipeline);

        await sut.GetAllAsync(new());

        pipeline.Parameters.Should().NotBeNull();
        pipeline.Parameters!.DTOToEntityPropertyMap.Should().BeSameAs(map);
    }

    [Fact]
    public async Task GetAllAsync_DefaultComparerMap_IsCopiedOncePerMapInstance()
    {
        // The copy is cached per map instance, so two services over one static map share it.
        var map = new Dictionary<string, string> { ["DisplayName"] = nameof(MapEntity.SortKey) };
        var first = new CapturingPipeline();
        var second = new CapturingPipeline();

        await CreateSut(map, first).GetAllAsync(new());
        await CreateSut(map, second).GetAllAsync(new());

        first.Parameters!.DTOToEntityPropertyMap.Should().NotBeSameAs(map);
        first.Parameters.DTOToEntityPropertyMap.Should().ContainKey("displayname");
        second.Parameters!.DTOToEntityPropertyMap.Should().BeSameAs(first.Parameters.DTOToEntityPropertyMap);
    }

    [Fact]
    public async Task GetAllAsync_MapWithKeysThatDifferOnlyByCase_Throws()
    {
        var sut = CreateSut(new Dictionary<string, string>
        {
            ["DisplayName"] = nameof(MapEntity.SortKey),
            ["displayname"] = nameof(MapEntity.Name),
        });

        var act = () => sut.GetAllAsync(new());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*differ only by case*");
    }

    /// <summary>Records the parameters it was handed and returns an empty page.</summary>
    private sealed class CapturingPipeline : IEntityQueryPipeline
    {
        public object? Captured { get; private set; }

        public EntityQueryParameters<MapEntity>? Parameters => Captured as EntityQueryParameters<MapEntity>;

        public Task<(IReadOnlyCollection<TEntity> Items, int TotalCount)> ExecuteAsync<TEntity, TIdentifierType>(
            IQueryable<TEntity> baseQuery,
            NavigationMetadata navigationMetadata,
            EntityQueryParameters<TEntity> parameters,
            Func<IReadOnlyCollection<TEntity>, NavigationMetadata, bool, bool, CancellationToken, Task> navigationPopulator,
            CancellationToken cancellationToken)
            where TEntity : AuditableBaseEntity<TIdentifierType>
            where TIdentifierType : notnull
        {
            Captured = parameters;
            return Task.FromResult<(IReadOnlyCollection<TEntity>, int)>(([], 0));
        }

        public Task<(IReadOnlyCollection<TResult> Items, int TotalCount)> ExecuteProjectedAsync<TEntity, TResult, TIdentifierType>(
            IQueryable<TEntity> baseQuery,
            EntityQueryParameters<TEntity> parameters,
            Func<IQueryable<TEntity>, IQueryable<TResult>> project,
            CancellationToken cancellationToken)
            where TEntity : AuditableBaseEntity<TIdentifierType>
            where TIdentifierType : notnull
        {
            Captured = parameters;
            return Task.FromResult<(IReadOnlyCollection<TResult>, int)>(([], 0));
        }
    }
}
