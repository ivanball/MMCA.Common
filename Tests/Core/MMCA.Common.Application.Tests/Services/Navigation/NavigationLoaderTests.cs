using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using Moq;

namespace MMCA.Common.Application.Tests.Services.Navigation;

public sealed class NavigationLoaderTests
{
    // ── LoadFKPropertyAsync ──
    [Fact]
    public async Task LoadFKPropertyAsync_WhenParentIdsExist_QueriesRepositoryAndAssigns()
    {
        var parent = new StubParent { Id = 1, ChildFKId = 10 };
        IReadOnlyCollection<StubParent> parents = [parent];

        var child = new StubChild { Id = 10 };
        var repo = new Mock<IReadRepository<StubChild, int>>();
        repo.Setup(r => r.ListAsync(It.IsAny<ISpecification<StubChild, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([child]);

        StubChild? assigned = null;

        await NavigationLoader.LoadFKPropertyAsync<StubParent, StubChild, int>(
            parents,
            p => p.ChildFKId,
            c => c.Id,
            repo.Object,
            (p, related) => assigned = related,
            CancellationToken.None);

        assigned.Should().BeSameAs(child);
    }

    [Fact]
    public async Task LoadFKPropertyAsync_WhenAllParentKeysAreNull_AssignsNull()
    {
        var parent = new StubParent { Id = 1, ChildFKId = null };
        IReadOnlyCollection<StubParent> parents = [parent];

        var repo = new Mock<IReadRepository<StubChild, int>>();
        var assignments = 0;
        StubChild? assigned = new() { Id = -1 };

        await NavigationLoader.LoadFKPropertyAsync<StubParent, StubChild, int>(
            parents,
            p => p.ChildFKId,
            c => c.Id,
            repo.Object,
            (p, related) =>
            {
                assignments++;
                assigned = related;
            },
            CancellationToken.None);

        assignments.Should().Be(1);
        assigned.Should().BeNull();
        repo.Verify(
            r => r.ListAsync(It.IsAny<ISpecification<StubChild, int>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task LoadFKPropertyAsync_WhenNoChildrenMatch_AssignsNull()
    {
        var parent = new StubParent { Id = 1, ChildFKId = 99 };
        IReadOnlyCollection<StubParent> parents = [parent];

        var repo = new Mock<IReadRepository<StubChild, int>>();
        repo.Setup(r => r.ListAsync(It.IsAny<ISpecification<StubChild, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        StubChild? assigned = new() { Id = -1 };

        await NavigationLoader.LoadFKPropertyAsync<StubParent, StubChild, int>(
            parents,
            p => p.ChildFKId,
            c => c.Id,
            repo.Object,
            (p, related) => assigned = related,
            CancellationToken.None);

        assigned.Should().BeNull();
    }

    // NAV-3: the key type is no longer restricted to value types, so a string-keyed target loads.
    [Fact]
    public async Task LoadFKPropertyAsync_WithAStringKeyedTarget_AssignsTheMatch()
    {
        var parent = new StubParent { Id = 1, Code = "eu" };
        IReadOnlyCollection<StubParent> parents = [parent];

        var region = new StubRegion { Id = "eu" };
        var repo = new Mock<IReadRepository<StubRegion, string>>();
        repo.Setup(r => r.ListAsync(It.IsAny<ISpecification<StubRegion, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([region]);

        StubRegion? assigned = null;

        await NavigationLoader.LoadFKPropertyAsync<StubParent, StubRegion, string>(
            parents,
            p => p.Code,
            r => r.Id,
            repo.Object,
            (p, related) => assigned = related,
            CancellationToken.None);

        assigned.Should().BeSameAs(region);
    }

    [Fact]
    public async Task LoadFKPropertyAsync_WhenTheParentKeyHasAnotherType_ThrowsNamingTheTypes()
    {
        IReadOnlyCollection<StubParent> parents = [new StubParent { Id = 1, ChildFKId = 10 }];
        var repo = new Mock<IReadRepository<StubChild, int>>();

        var act = () => NavigationLoader.LoadFKPropertyAsync<StubParent, StubChild, int>(
            parents,
            p => (long?)p.ChildFKId,
            c => c.Id,
            repo.Object,
            (_, _) => { },
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Int64*Int32*");
    }

    // NAV-1: the child read is bounded server-side and an overflow throws rather than truncating.
    [Fact]
    public async Task LoadChildrenPropertyAsync_ReadsAtMostOneRowPastTheCeiling()
    {
        IReadOnlyCollection<StubParent> parents = [new StubParent { Id = 1 }];
        ISpecification<StubChild, int>? read = null;
        var repo = new Mock<IReadRepository<StubChild, int>>();
        repo.Setup(r => r.ListAsync(It.IsAny<ISpecification<StubChild, int>>(), It.IsAny<CancellationToken>()))
            .Callback<ISpecification<StubChild, int>, CancellationToken>((spec, _) => read = spec)
            .ReturnsAsync([]);

        await NavigationLoader.LoadChildrenPropertyAsync<StubParent, int, StubChild, int>(
            parents, p => p.Id, c => c.ParentId, repo.Object, (_, _) => { }, CancellationToken.None);

        var specification = read.Should().BeAssignableTo<MMCA.Common.Domain.Specifications.QuerySpecification<StubChild, int>>().Subject;
        specification.Take.Should().Be(NavigationLoader.MaxChildRowsPerLoad + 1);
        specification.OrderBy.Should().ContainSingle();
        specification.Criteria.Compile()(new StubChild { Id = 1, ParentId = 1 }).Should().BeTrue();
        specification.Criteria.Compile()(new StubChild { Id = 2, ParentId = 2 }).Should().BeFalse();
    }

    [Fact]
    public async Task LoadChildrenPropertyAsync_WhenTheReadPassesTheCeiling_ThrowsInsteadOfTruncating()
    {
        IReadOnlyCollection<StubParent> parents = [new StubParent { Id = 1 }];
        var overflow = Enumerable.Range(1, NavigationLoader.MaxChildRowsPerLoad + 1)
            .Select(i => new StubChild { Id = i, ParentId = 1 })
            .ToList();
        var repo = new Mock<IReadRepository<StubChild, int>>();
        repo.Setup(r => r.ListAsync(It.IsAny<ISpecification<StubChild, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(overflow);
        var assigned = false;

        var act = () => NavigationLoader.LoadChildrenPropertyAsync<StubParent, int, StubChild, int>(
            parents, p => p.Id, c => c.ParentId, repo.Object, (_, _) => assigned = true, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*StubChild*ParentId*10000*");
        assigned.Should().BeFalse();
    }

    // ── LoadChildrenPropertyAsync ──
    [Fact]
    public async Task LoadChildrenPropertyAsync_WhenParentsExist_QueriesAndAssignsChildren()
    {
        var parent = new StubParent { Id = 1 };
        IReadOnlyCollection<StubParent> parents = [parent];

        var child = new StubChild { Id = 10, ParentId = 1 };
        var repo = new Mock<IReadRepository<StubChild, int>>();
        repo.Setup(r => r.ListAsync(It.IsAny<ISpecification<StubChild, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([child]);

        List<StubChild>? assigned = null;

        await NavigationLoader.LoadChildrenPropertyAsync<StubParent, int, StubChild, int>(
            parents,
            p => p.Id,
            c => c.ParentId,
            repo.Object,
            (p, list) => assigned = list,
            CancellationToken.None);

        assigned.Should().NotBeNull();
        assigned.Should().ContainSingle().Which.ParentId.Should().Be(1);
    }

    [Fact]
    public async Task LoadChildrenPropertyAsync_WhenNoParents_AssignsEmptyLists()
    {
        IReadOnlyCollection<StubParent> parents = [];
        var repo = new Mock<IReadRepository<StubChild, int>>();

        await NavigationLoader.LoadChildrenPropertyAsync<StubParent, int, StubChild, int>(
            parents,
            p => p.Id,
            c => c.ParentId,
            repo.Object,
            (_, _) => { },
            CancellationToken.None);

        repo.Verify(
            r => r.ListAsync(It.IsAny<ISpecification<StubChild, int>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task LoadChildrenPropertyAsync_WhenChildHasNoMatchingParent_AssignsEmptyList()
    {
        var parent = new StubParent { Id = 1 };
        IReadOnlyCollection<StubParent> parents = [parent];

        var repo = new Mock<IReadRepository<StubChild, int>>();
        repo.Setup(r => r.ListAsync(It.IsAny<ISpecification<StubChild, int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        List<StubChild>? assigned = null;

        await NavigationLoader.LoadChildrenPropertyAsync<StubParent, int, StubChild, int>(
            parents,
            p => p.Id,
            c => c.ParentId,
            repo.Object,
            (p, list) => assigned = list,
            CancellationToken.None);

        assigned.Should().NotBeNull();
        assigned.Should().BeEmpty();
    }
}

// ── Test entity types (must be public for Moq DynamicProxy) ──
public class StubParent : AuditableBaseEntity<int>
{
    public int? ChildFKId { get; set; }

    public string? Code { get; set; }
}

public class StubRegion : AuditableBaseEntity<string>;

public class StubChild : AuditableBaseEntity<int>
{
    public int ParentId { get; set; }
}
