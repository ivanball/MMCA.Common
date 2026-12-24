using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.DTOs;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Services.Query.EntityQuery;

/// <summary>
/// An in-memory queryable has no database model, so every member of the entity can be read: sorting and
/// filtering by a calculated property works there, although the same request is refused for a query a
/// database answers.
/// </summary>
public sealed class EntityQueryServiceInMemoryMemberTests
{
    // -- Controls: green before the refusal exists, and they must stay green --
    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public async Task SortByACalculatedProperty_OverAnInMemoryQueryable_OrdersTheRows(int? pageNumber)
    {
        var result = await CreateSut().GetAllAsync(
            new() { SortColumn = "subtotal", PageNumber = pageNumber, PageSize = pageNumber is null ? null : 10 },
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Items.Cast<BasketDTO>().Select(b => b.Id).Should().Equal(2, 3, 1);
    }

    [Fact]
    public async Task FilterOnACalculatedProperty_OverAnInMemoryQueryable_NarrowsTheRows()
    {
        var result = await CreateSut().GetAllAsync(
            new() { Filters = new() { ["isGuest"] = ("IS", "true") } },
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Items.Cast<BasketDTO>().Select(b => b.Id).Should().Equal(1, 3);
    }

    private static EntityQueryService<Basket, BasketDTO, int> CreateSut()
    {
        List<Basket> rows =
        [
            new() { Id = 1, Quantity = 30 },
            new() { Id = 2, Quantity = 10, CustomerId = 7 },
            new() { Id = 3, Quantity = 20 },
        ];

        var repository = new Mock<IReadRepository<Basket, int>>();
        repository.Setup(r => r.TableNoTracking).Returns(rows.AsQueryable());

        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.GetReadRepository<Basket, int>()).Returns(repository.Object);

        var navigation = new Mock<INavigationMetadataProvider>();
        navigation.Setup(n => n.BuildIncludes<Basket>(It.IsAny<bool>(), It.IsAny<bool>())).Returns(new NavigationMetadata());

        return new EntityQueryService<Basket, BasketDTO, int>(
            unitOfWork.Object,
            navigation.Object,
            new EntityQueryPipeline(new InMemoryQueryableExecutor()),
            new BasketMapper(),
            Mock.Of<INavigationPopulator<Basket>>());
    }

    public sealed class Basket : AuditableBaseEntity<int>
    {
        public int Quantity { get; set; }

        public int? CustomerId { get; set; }

        public int Subtotal => Quantity * 2;

        public bool IsGuest => CustomerId is null;
    }

    public sealed record BasketDTO : IBaseDTO<int>
    {
        public required int Id { get; init; }

        public int Subtotal { get; init; }

        public bool IsGuest { get; init; }
    }

    private sealed class BasketMapper : IEntityDTOMapper<Basket, BasketDTO, int>
    {
        public BasketDTO MapToDTO(Basket entity) => new() { Id = entity.Id, Subtotal = entity.Subtotal, IsGuest = entity.IsGuest };
    }
}
