using System.Linq.Expressions;
using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Crud;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Application.Tests.UseCases.Crud.Scoping;

/// <summary>
/// STRIDE-E-003: the update, delete and child-entity handlers apply the caller's registered scope in
/// the one query that loads the target, with no controller involved, so a write sent from any path
/// (gRPC, MCP, an internal command, a custom action) cannot reach another owner's record.
/// </summary>
public sealed class WriteHandlerScopeTests
{
    private const int Mine = 1;
    private const int Theirs = 2;

    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IRepository<OrderAggregate, int>> _repository = new();
    private readonly List<OrderAggregate> _store = [Order(Mine, "mine"), Order(Theirs, "theirs")];
    private readonly List<(IEnumerable<string>? Includes, bool AsTracking)> _scopedLoads = [];

    public WriteHandlerScopeTests()
    {
        _unitOfWork.Setup(u => u.GetRepository<OrderAggregate, int>()).Returns(_repository.Object);
        _unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);
        _repository
            .Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Expression<Func<OrderAggregate, bool>>>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns((Expression<Func<OrderAggregate, bool>> where, IEnumerable<string>? includes, bool asTracking, bool _, CancellationToken _) =>
            {
                _scopedLoads.Add((includes, asTracking));
                return Task.FromResult(_store.AsQueryable().FirstOrDefault(where));
            });
        _repository
            .Setup(r => r.GetByIdAsync(It.IsAny<int>(), It.IsAny<IEnumerable<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int id, IEnumerable<string> _, bool _, CancellationToken _) => _store.Find(o => o.Id == id));
        _repository
            .Setup(r => r.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int id, CancellationToken _) => _store.Find(o => o.Id == id));
    }

    // -- Delete --
    [Fact]
    public async Task Delete_OfARecordOutsideTheScope_AnswersNotFound_AndDeletesNothing()
    {
        Scoped();

        var result = await new DeleteEntityHandler<OrderAggregate, int>(_unitOfWork.Object)
            .HandleAsync(new DeleteEntityCommand<OrderAggregate, int>(Theirs), TestContext.Current.CancellationToken);

        result.Errors.Should().ContainSingle(e => e.Type == ErrorType.NotFound, "an out-of-scope id answers exactly like a missing one");
        _store.Single(o => o.Id == Theirs).IsDeleted.Should().BeFalse();
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_OfARecordInsideTheScope_LoadsItOnce_AndDeletes()
    {
        Scoped();

        var result = await new DeleteEntityHandler<OrderAggregate, int>(_unitOfWork.Object)
            .HandleAsync(new DeleteEntityCommand<OrderAggregate, int>(Mine), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        _store.Single(o => o.Id == Mine).IsDeleted.Should().BeTrue();
        AssertSingleScopedLoad(expectedIncludes: [], expectedTracking: true);
    }

    // -- Update (MutateEntityHandlerBase) --
    [Fact]
    public async Task Update_OfARecordOutsideTheScope_AnswersNotFound_AndChangesNothing()
    {
        Scoped();

        var result = await new TestRenameOrderHandler(_unitOfWork.Object, [])
            .HandleAsync(new RenameOrderCommand(Theirs, "taken", null), TestContext.Current.CancellationToken);

        result.Errors.Should().ContainSingle(e => e.Type == ErrorType.NotFound);
        _store.Single(o => o.Id == Theirs).Name.Should().Be("theirs");
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Update_OfARecordInsideTheScope_LoadsItOnce_WithTheDeclaredIncludesAndTracking()
    {
        Scoped();

        var result = await new TestRenameOrderHandler(_unitOfWork.Object, [])
            .HandleAsync(new RenameOrderCommand(Mine, "renamed", null), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        _store.Single(o => o.Id == Mine).Name.Should().Be("renamed");
        AssertSingleScopedLoad(expectedIncludes: [nameof(OrderAggregate.Lines)], expectedTracking: true);
    }

    // -- Child entities --
    [Fact]
    public async Task AddChild_ToAParentOutsideTheScope_AnswersNotFound_AndAddsNothing()
    {
        Scoped();

        var result = await new TestAddOrderLineHandler(_unitOfWork.Object)
            .HandleAsync(new AddOrderLineCommand(Theirs, 7), TestContext.Current.CancellationToken);

        result.Errors.Should().ContainSingle(e => e.Type == ErrorType.NotFound);
        _store.Single(o => o.Id == Theirs).Lines.Should().BeEmpty();
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddChild_ToAParentInsideTheScope_LoadsItOnce_AndAdds()
    {
        Scoped();

        var result = await new TestAddOrderLineHandler(_unitOfWork.Object)
            .HandleAsync(new AddOrderLineCommand(Mine, 7), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        AssertSingleScopedLoad(expectedIncludes: [nameof(OrderAggregate.Lines)], expectedTracking: true);
    }

    [Fact]
    public async Task RemoveChild_FromAParentOutsideTheScope_AnswersNotFound_AndRemovesNothing()
    {
        _store.Single(o => o.Id == Theirs).AddLine(7);
        Scoped();

        var result = await new TestRemoveOrderLineHandler(_unitOfWork.Object)
            .HandleAsync(new RemoveOrderLineCommand(Theirs, 7), TestContext.Current.CancellationToken);

        result.Errors.Should().ContainSingle(e => e.Type == ErrorType.NotFound);
        _store.Single(o => o.Id == Theirs).Lines.Should().ContainSingle();
    }

    // -- No scope: no change --
    [Fact]
    public async Task AnUnscopedCaller_LoadsByIdExactlyAsBefore()
    {
        _unitOfWork.As<IEntityScopeSource>()
            .Setup(s => s.GetScopeAsync<OrderAggregate, int>(It.IsAny<CancellationToken>()))
            .ReturnsAsync((Specification<OrderAggregate, int>?)null);

        var result = await new DeleteEntityHandler<OrderAggregate, int>(_unitOfWork.Object)
            .HandleAsync(new DeleteEntityCommand<OrderAggregate, int>(Theirs), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        _scopedLoads.Should().BeEmpty();
        _repository.Verify(r => r.GetByIdAsync(Theirs, It.IsAny<CancellationToken>()), Times.Once);
    }

    // -- The composed predicate --
    [Fact]
    public void ById_AdmitsOnlyTheTargetAndOnlyInsideTheScope()
    {
        var predicate = EntityScope.ById<OrderAggregate, int>(MineOnly(), Mine).Compile();

        predicate(_store.Single(o => o.Id == Mine)).Should().BeTrue();
        predicate(_store.Single(o => o.Id == Theirs)).Should().BeFalse();
        EntityScope.ById<OrderAggregate, int>(MineOnly(), Theirs).Compile()(_store.Single(o => o.Id == Theirs))
            .Should().BeFalse("the id matches but the scope excludes the record");
    }

    private static InlineSpecification<OrderAggregate, int> MineOnly() => new(o => o.Name == "mine");

    private static OrderAggregate Order(int id, string name)
    {
        var order = new OrderAggregate { Id = id };
        order.Rename(name);
        return order;
    }

    private void Scoped() =>
        _unitOfWork.As<IEntityScopeSource>()
            .Setup(s => s.GetScopeAsync<OrderAggregate, int>(It.IsAny<CancellationToken>()))
            .ReturnsAsync(MineOnly());

    private void AssertSingleScopedLoad(string[] expectedIncludes, bool expectedTracking)
    {
        _scopedLoads.Should().ContainSingle("the scope is applied in the one query that loads the target");
        _scopedLoads[0].Includes.Should().BeEquivalentTo(expectedIncludes);
        _scopedLoads[0].AsTracking.Should().Be(expectedTracking);
        _repository.Verify(r => r.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _repository.Verify(
            r => r.GetByIdAsync(It.IsAny<int>(), It.IsAny<IEnumerable<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
