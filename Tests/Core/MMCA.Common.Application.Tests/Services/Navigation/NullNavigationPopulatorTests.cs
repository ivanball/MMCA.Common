using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Domain.Entities;

namespace MMCA.Common.Application.Tests.Services.Navigation;

public sealed class NullNavigationPopulatorTests
{
    private sealed class StubEntity : AuditableBaseEntity<int>;

    [Fact]
    public Task PopulateAsync_CompletesImmediately()
    {
        var populator = new NullNavigationPopulator<StubEntity>();
        IReadOnlyCollection<StubEntity> entities = [new StubEntity { Id = 1 }];
        var metadata = new NavigationMetadata();

        var task = populator.PopulateAsync(entities, metadata, true, true, CancellationToken.None);

        task.IsCompleted.Should().BeTrue();
        return task;
    }

    [Fact]
    public Task PopulateAsync_WithEmptyCollection_CompletesImmediately()
    {
        var populator = new NullNavigationPopulator<StubEntity>();
        IReadOnlyCollection<StubEntity> entities = [];
        var metadata = new NavigationMetadata();

        var task = populator.PopulateAsync(entities, metadata, false, false, CancellationToken.None);

        task.IsCompleted.Should().BeTrue();
        return task;
    }

    [Fact]
    public void PopulateAsync_ImplementsINavigationPopulator() =>
        new NullNavigationPopulator<StubEntity>().Should().BeAssignableTo<INavigationPopulator<StubEntity>>();

    [Theory]
    [InlineData(NavigationType.ForeignKey)]
    [InlineData(NavigationType.ChildCollection)]
    public void Handles_IsFalse_ForEveryNavigation(NavigationType type) =>
        new NullNavigationPopulator<StubEntity>()
            .Handles(new NavigationPropertyInfo("Nav", type, typeof(StubEntity), typeof(StubEntity)))
            .Should().BeFalse("the default loads nothing, so the host-start check must treat a cross-source navigation left on it as uncovered");
}
