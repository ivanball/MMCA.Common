using System.Globalization;
using System.Linq.Expressions;
using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Application.UseCases.Crud.Restore;
using MMCA.Common.Application.UseCases.Crud.Scoping;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;
using Moq;

namespace MMCA.Common.Application.Tests.UseCases.Crud.Restore;

/// <summary>
/// The generic restore handler: one tracked load with the soft-delete filter lifted (inside the
/// caller's scope when there is one), the pre-restore hook, the aggregate's own
/// <c>Reactivate()</c>, then one save and the log hook. Every refusal saves nothing.
/// </summary>
public sealed class RestoreEntityHandlerTests
{
    private const string Mine = "mine";
    private const string Theirs = "theirs";

    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IRepository<RestorableTestAggregate, int>> _repository = new();
    private readonly List<RestorableTestAggregate> _store = [];
    private readonly List<LoadCall> _loads = [];
    private readonly List<string> _calls = [];

    public RestoreEntityHandlerTests()
    {
        _unitOfWork.Setup(u => u.GetRepository<RestorableTestAggregate, int>()).Returns(_repository.Object);
        _unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("save"))
            .ReturnsAsync(1);
        _repository
            .Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Expression<Func<RestorableTestAggregate, bool>>>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns((Expression<Func<RestorableTestAggregate, bool>> where, IEnumerable<string>? includes, bool asTracking, bool ignoreQueryFilters, CancellationToken token) =>
            {
                _loads.Add(new LoadCall(where, includes, asTracking, ignoreQueryFilters, token));
                return Task.FromResult(_store.AsQueryable().FirstOrDefault(where));
            });
    }

    // -- Assertion 7: the happy path --
    [Fact]
    public async Task HandleAsync_RemovedRoot_IsBroughtBackActive_AndSavedOnce()
    {
        var removed = Store(RestorableTestAggregate.Removed(1, Mine));
        var otherRemoved = Store(RestorableTestAggregate.Removed(2, Mine));
        using var cts = new CancellationTokenSource();

        var result = await new RestoreEntityHandler<RestorableTestAggregate, int>(_unitOfWork.Object)
            .HandleAsync(new RestoreEntityCommand<RestorableTestAggregate, int>(1), cts.Token);

        result.IsSuccess.Should().BeTrue();
        removed.IsDeleted.Should().BeFalse("a successful restore brings the row back into the active set");
        otherRemoved.IsDeleted.Should().BeTrue();
        _unitOfWork.Verify(u => u.SaveChangesAsync(cts.Token), Times.Once);

        var load = _loads.Should().ContainSingle("the aggregate is loaded in exactly one query").Subject;
        load.AsTracking.Should().BeTrue("an untracked load would turn the restore into a silent no-op");
        load.IgnoreQueryFilters.Should().BeTrue("a removed row is invisible behind the soft-delete filter");
        load.Includes.Should().NotBeNull().And.BeEmpty("the default Includes is empty");
        load.Token.Should().Be(cts.Token);
        var predicate = load.Where.Compile();
        predicate(removed).Should().BeTrue();
        predicate(otherRemoved).Should().BeFalse("the predicate matches only the row whose Id is the command's");
        _repository.Verify(
            r => r.FirstOrDefaultAsync(
                It.IsAny<Expression<Func<RestorableTestAggregate, bool>>>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task HandleAsync_Success_SavesThenLogs()
    {
        Store(RestorableTestAggregate.Removed(1, Mine));

        var result = await new RecordingRestoreHandler(_unitOfWork.Object, _calls)
            .HandleAsync(new RestoreEntityCommand<RestorableTestAggregate, int>(1), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        _calls.Should().Equal("restoring:1", "save", "log:1");
    }

    [Fact]
    public async Task HandleAsync_LoadsWithTheDeclaredIncludes()
    {
        Store(RestorableTestAggregate.Removed(1, Mine));

        await new RecordingRestoreHandler(_unitOfWork.Object, _calls, includes: ["Lines", "Notes"])
            .HandleAsync(new RestoreEntityCommand<RestorableTestAggregate, int>(1), TestContext.Current.CancellationToken);

        var load = _loads.Should().ContainSingle().Subject;
        load.Includes.Should().Equal("Lines", "Notes");
        load.AsTracking.Should().BeTrue();
        load.IgnoreQueryFilters.Should().BeTrue();
    }

    // -- Assertion 8: the refusals --
    [Fact]
    public async Task HandleAsync_MissingId_IsNotFound_AndSavesNothing()
    {
        Store(RestorableTestAggregate.Removed(1, Mine));

        var result = await new RestoreEntityHandler<RestorableTestAggregate, int>(_unitOfWork.Object)
            .HandleAsync(new RestoreEntityCommand<RestorableTestAggregate, int>(99), TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle()
            .Which.Should().Be(Error.NotFound.For<RestorableTestAggregate>("RestoreEntityHandler"));
        result.Errors.Single().Type.Should().Be(ErrorType.NotFound);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_ActiveRow_FailsWithNotDeleted_AndSavesNothing()
    {
        var active = Store(RestorableTestAggregate.Active(1, Mine));

        var result = await new RestoreEntityHandler<RestorableTestAggregate, int>(_unitOfWork.Object)
            .HandleAsync(new RestoreEntityCommand<RestorableTestAggregate, int>(1), TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Entity.NotDeleted");
        active.IsDeleted.Should().BeFalse();
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_OnRestoringRefuses_ReturnsTheRefusalUnchanged_AndTheRowStaysRemoved()
    {
        var removed = Store(RestorableTestAggregate.Removed(1, Mine));
        var refusal = Result.Failure(Error.Conflict("Restorable.NameTaken", "An active row already uses this name."));

        var result = await new RecordingRestoreHandler(_unitOfWork.Object, _calls, refusal)
            .HandleAsync(new RestoreEntityCommand<RestorableTestAggregate, int>(1), TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().Equal(refusal.Errors);
        removed.IsDeleted.Should().BeTrue("the refusal runs before Reactivate()");
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // -- Assertion 9: the caller's scope --
    [Fact]
    public async Task HandleAsync_RowOutsideTheScope_IsNotFound_AndStaysRemoved()
    {
        Store(RestorableTestAggregate.Removed(1, Mine));
        var theirs = Store(RestorableTestAggregate.Removed(2, Theirs));
        Scoped();

        var result = await new RestoreEntityHandler<RestorableTestAggregate, int>(_unitOfWork.Object)
            .HandleAsync(new RestoreEntityCommand<RestorableTestAggregate, int>(2), TestContext.Current.CancellationToken);

        result.Errors.Should().ContainSingle(e => e.Type == ErrorType.NotFound, "an out-of-scope id answers exactly like a missing one");
        theirs.IsDeleted.Should().BeTrue();
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);

        var load = _loads.Should().ContainSingle("the scope is applied in the one query that loads the target").Subject;
        load.IgnoreQueryFilters.Should().BeTrue();
        load.AsTracking.Should().BeTrue();
        load.Where.Compile()(theirs).Should().BeFalse("the id matches but the scope excludes the row");
    }

    [Fact]
    public async Task HandleAsync_RowInsideTheScope_IsRestored_ThroughTheOneScopedLoad()
    {
        var mine = Store(RestorableTestAggregate.Removed(1, Mine));
        var theirs = Store(RestorableTestAggregate.Removed(2, Theirs));
        Scoped();

        var result = await new RestoreEntityHandler<RestorableTestAggregate, int>(_unitOfWork.Object)
            .HandleAsync(new RestoreEntityCommand<RestorableTestAggregate, int>(1), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        mine.IsDeleted.Should().BeFalse();
        var load = _loads.Should().ContainSingle().Subject;
        load.IgnoreQueryFilters.Should().BeTrue();
        load.AsTracking.Should().BeTrue();
        var predicate = load.Where.Compile();
        predicate(mine).Should().BeTrue();
        predicate(theirs).Should().BeFalse();
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    private RestorableTestAggregate Store(RestorableTestAggregate entity)
    {
        _store.Add(entity);
        return entity;
    }

    private void Scoped() =>
        _unitOfWork.As<IEntityScopeSource>()
            .Setup(s => s.GetScopeAsync<RestorableTestAggregate, int>(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InlineSpecification<RestorableTestAggregate, int>(e => e.Owner == Mine));

    private sealed record LoadCall(
        Expression<Func<RestorableTestAggregate, bool>> Where,
        IEnumerable<string>? Includes,
        bool AsTracking,
        bool IgnoreQueryFilters,
        CancellationToken Token);

    /// <summary>A derived handler that records the hooks and can refuse or declare includes.</summary>
    private sealed class RecordingRestoreHandler(
        IUnitOfWork unitOfWork,
        List<string> calls,
        Result? refusal = null,
        string[]? includes = null)
        : RestoreEntityHandler<RestorableTestAggregate, int>(unitOfWork)
    {
        protected override IEnumerable<string> Includes => includes ?? base.Includes;

        protected override Task<Result> OnRestoringAsync(
            RestorableTestAggregate entity,
            RestoreEntityCommand<RestorableTestAggregate, int> command,
            CancellationToken cancellationToken)
        {
            calls.Add("restoring:" + entity.Id.ToString(CultureInfo.InvariantCulture));
            return Task.FromResult(refusal ?? Result.Success());
        }

        protected override void LogRestored(RestorableTestAggregate entity, RestoreEntityCommand<RestorableTestAggregate, int> command) =>
            calls.Add("log:" + entity.Id.ToString(CultureInfo.InvariantCulture));
    }
}

// -- Test types (public for Moq DynamicProxy) --

/// <summary>
/// A soft-deletable aggregate that publishes <see cref="IReactivatable"/>. The removal stamps are
/// overridden so a test can give a removed row its <c>DeletedOn</c>/<c>DeletedBy</c> without the
/// audit interceptor.
/// </summary>
public sealed class RestorableTestAggregate : AuditableAggregateRootEntity<int>, IReactivatable
{
    private DateTime? _deletedOn;
    private UserIdentifierType? _deletedBy;

    public string Owner { get; set; } = string.Empty;

    public override DateTime? DeletedOn => _deletedOn;

    public override UserIdentifierType? DeletedBy => _deletedBy;

    public static RestorableTestAggregate Active(int id, string owner) => new() { Id = id, Owner = owner };

    public static RestorableTestAggregate Removed(int id, string owner, DateTime? deletedOn = null, UserIdentifierType? deletedBy = null)
    {
        var entity = Active(id, owner);
        entity.Delete().IsSuccess.Should().BeTrue();
        entity._deletedOn = deletedOn;
        entity._deletedBy = deletedBy;
        return entity;
    }

    public Result Reactivate() => Undelete();
}

/// <summary>The DTO of <see cref="RestorableTestAggregate"/>.</summary>
public sealed record RestorableTestDTO : IBaseDTO<int>
{
    public required int Id { get; init; }

    public string Owner { get; init; } = string.Empty;
}

/// <summary>A plain mapper (not a mock), so the default <c>MapToDTOs</c> runs through <c>MapToDTO</c>.</summary>
public sealed class RestorableTestMapper : IEntityDTOMapper<RestorableTestAggregate, RestorableTestDTO, int>
{
    public RestorableTestDTO MapToDTO(RestorableTestAggregate entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return new RestorableTestDTO { Id = entity.Id, Owner = entity.Owner };
    }
}
