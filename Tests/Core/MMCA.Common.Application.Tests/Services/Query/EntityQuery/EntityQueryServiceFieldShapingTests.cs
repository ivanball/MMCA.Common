using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.DTOs;
using MMCA.Common.Shared.ValueObjects.Contact;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Services.Query.EntityQuery;

/// <summary>
/// <c>fields=</c> trims the response, never the entity: the mapper always receives a complete
/// entity, whatever its constructors look like and whichever of its members the mapper reads.
/// </summary>
public sealed class EntityQueryServiceFieldShapingTests
{
    /// <summary>
    /// An aggregate as the domain layer writes them: no parameterless constructor, and a value
    /// object the mapper dereferences.
    /// </summary>
    public sealed class Account : AuditableBaseEntity<int>
    {
        [SetsRequiredMembers]
        public Account(int id, string name, Email email)
        {
            Id = id;
            Name = name;
            Email = email;
        }

        public string Name { get; private set; }

        public Email Email { get; private set; }
    }

    public sealed class AccountDTO : IBaseDTO<int>
    {
        public required int Id { get; init; }

        public string Name { get; init; } = string.Empty;

        public string Email { get; init; } = string.Empty;

        /// <summary>Computed by the mapper from two entity members; the entity has no such property.</summary>
        public string Label { get; init; } = string.Empty;
    }

    private sealed class AccountMapper : IEntityDTOMapper<Account, AccountDTO, int>
    {
        public AccountDTO MapToDTO(Account entity) => new()
        {
            Id = entity.Id,
            Name = entity.Name,
            Email = entity.Email.Value,
            Label = $"{entity.Name} <{entity.Email.Value}>",
        };

        public IReadOnlyCollection<AccountDTO> MapToDTOs(IReadOnlyCollection<Account> entityCollection) =>
            [.. entityCollection.Select(MapToDTO)];
    }

    private sealed class AccountProjector : IEntityDTOProjector<Account, AccountDTO, int>
    {
        public IQueryable<AccountDTO> ProjectTo(IQueryable<Account> source) =>
            source.Select(a => new AccountDTO { Id = a.Id, Name = a.Name, Email = a.Email.Value });
    }

    /// <summary>Maps one alias that exists for sorting only: neither the DTO nor the entity declares it.</summary>
    private sealed class AccountQueryService : EntityQueryService<Account, AccountDTO, int>
    {
        public AccountQueryService(IUnitOfWork unitOfWork, INavigationMetadataProvider metadata, IEntityQueryPipeline pipeline)
            : base(unitOfWork, metadata, pipeline, new AccountMapper(), Mock.Of<INavigationPopulator<Account>>())
        {
        }

        public AccountQueryService(
            IUnitOfWork unitOfWork,
            INavigationMetadataProvider metadata,
            IEntityQueryPipeline pipeline,
            AccountProjector projector)
            : base(unitOfWork, metadata, pipeline, new AccountMapper(), Mock.Of<INavigationPopulator<Account>>(), projector)
        {
        }

        protected override IReadOnlyDictionary<string, string> DTOToEntityPropertyMap { get; } =
            new Dictionary<string, string> { ["ContactAddress"] = "Email.Value" };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAllAsync_AFieldSubset_IsShapedFromACompleteEntity(bool crossSourceInclude)
    {
        var sut = CreateSut(crossSourceInclude);

        var result = await sut.GetAllAsync(new() { Fields = "Name" });

        result.IsSuccess.Should().BeTrue();
        var row = result.Value!.Items.Cast<IDictionary<string, object?>>().Should().ContainSingle().Subject;
        row.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("name", "Ada"));
    }

    [Fact]
    public async Task GetAllAsync_AFieldTheMapperComputes_CarriesItsRealValue()
    {
        var sut = CreateSut(crossSourceInclude: false);

        var result = await sut.GetAllAsync(new() { Fields = "Id,Label" });

        result.IsSuccess.Should().BeTrue("fields= names response properties, and the response carries Label");
        var row = result.Value!.Items.Cast<IDictionary<string, object?>>().Should().ContainSingle().Subject;
        row["label"].Should().Be("Ada <ada@example.com>");
    }

    [Fact]
    public async Task GetByIdAsync_AFieldSubset_IsShapedFromACompleteEntity()
    {
        var sut = CreateSut(crossSourceInclude: false);

        var result = await sut.GetByIdAsync(new() { Id = 1, Fields = "Id,Label" });

        result.IsSuccess.Should().BeTrue();
        var row = result.Value.Should().BeAssignableTo<IDictionary<string, object?>>().Subject;
        row.Should().HaveCount(2);
        row["id"].Should().Be(1);
        row["label"].Should().Be("Ada <ada@example.com>");
    }

    [Fact]
    public async Task GetAllAsync_AnUnknownField_IsStillRefused()
    {
        var sut = CreateSut(crossSourceInclude: false);

        var result = await sut.GetAllAsync(new() { Fields = "Name,CreatedBy" });

        result.IsFailure.Should().BeTrue("the response has no CreatedBy, so there is nothing to shape");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAllAsync_ASortOnlyAlias_IsRefused(bool withProjector)
    {
        var sut = CreateSut(crossSourceInclude: false, withProjector);

        var result = await sut.GetAllAsync(new() { Fields = "ContactAddress" });

        result.IsFailure.Should().BeTrue(
            "the property map names a sort key the response does not carry, so every row would be shaped into an empty object");
    }

    private static AccountQueryService CreateSut(bool crossSourceInclude, bool withProjector = false)
    {
        List<Account> rows = [new(1, "Ada", Email.Create("ada@example.com").Value!)];

        var repository = new Mock<IReadRepository<Account, int>>();
        repository.SetupGet(r => r.TableNoTracking).Returns(rows.AsQueryable());

        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.GetReadRepository<Account, int>()).Returns(repository.Object);

        var navigationMetadata = new NavigationMetadata();
        if (crossSourceInclude)
        {
            navigationMetadata.AddUnsupported(
                new NavigationPropertyInfo("Elsewhere", NavigationType.ForeignKey, typeof(Account), typeof(Account)));
        }

        var navigationMetadataProvider = new Mock<INavigationMetadataProvider>();
        navigationMetadataProvider
            .Setup(p => p.BuildIncludes<Account>(It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(navigationMetadata);

        var pipeline = new EntityQueryPipeline(new InMemoryQueryableExecutor());

        return withProjector
            ? new AccountQueryService(unitOfWork.Object, navigationMetadataProvider.Object, pipeline, new AccountProjector())
            : new AccountQueryService(unitOfWork.Object, navigationMetadataProvider.Object, pipeline);
    }
}
