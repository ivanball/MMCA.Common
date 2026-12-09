using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Controllers;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Architecture.Tests.ControllerConventionFixtures;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Testing.Architecture;
using static MMCA.Common.Architecture.Tests.Api.AnonymousEndpointTestsBaseTests;
using static MMCA.Common.Architecture.Tests.Api.PublicCachedReadScopeTestsBaseTests;

namespace MMCA.Common.Architecture.Tests.Api;

/// <summary>
/// Adversarial coverage for <see cref="EntityReadScopeDeclarationTestsBase"/>: each assertion must FAIL
/// on the drift it claims to catch. The scan is narrowed (through <c>IncludeController</c>) to the
/// fixtures named here, because this assembly holds many other controller fixtures. The drifted
/// subclasses are private so xUnit does not collect their inherited facts as (deliberately failing)
/// tests of their own.
/// </summary>
public sealed class EntityReadScopeDeclarationTestsBaseTests
{
    private static readonly Type[] Fixtures =
    [
        typeof(UnscopedFixtureController),
        typeof(ExportHookFixtureController),
        typeof(ScopedUncachedFixtureController),
        typeof(InheritsPublicCachedReadsFixtureController),
    ];

    [Fact]
    public void Base_Fails_WhenAnEntityControllerDeclaresNoReadScope()
    {
        var assert = new DriftedTests().EntityControllers_DeclareTheirReadScope;

        assert.Should().Throw<Exception>().Which.Message.Should().Contain(
            nameof(UnscopedFixtureController),
            "a controller that overrides neither hook and carries no [PublicCachedReads] scopes nothing");
    }

    [Fact]
    public void Base_Reports_OnlyTheUndeclaredController()
    {
        var reported = new DriftedTests().UndeclaredControllersForTest();

        reported.Should().Equal(
            [typeof(UnscopedFixtureController).FullName!],
            "either hook override declares a scope, and [PublicCachedReads] (inherited here) declares the rows public");
    }

    [Fact]
    public void Base_Accepts_AReviewedUnscopedController()
    {
        var reviewed = new ReviewedTests();

        var assert = () =>
        {
            reviewed.EntityControllers_DeclareTheirReadScope();
            reviewed.ReviewedUnscopedControllers_HaveNoStaleEntries();
            reviewed.ScannedEntityControllers_MeetTheFloor();
        };

        assert.Should().NotThrow("a reviewed controller whose every caller may read every row is what the list is for");
    }

    [Fact]
    public void Base_Fails_WhenAReviewedEntryNamesAScopedController()
    {
        var assert = new StaleTests().ReviewedUnscopedControllers_HaveNoStaleEntries;

        var message = assert.Should().Throw<Exception>().Which.Message;
        message.Should().Contain(nameof(ScopedUncachedFixtureController), "a controller that now declares a scope no longer needs the review");
        message.Should().Contain("NoLongerThere", "a renamed or removed controller leaves its entry behind");
    }

    [Fact]
    public void Base_Fails_WhenNothingWasScanned()
    {
        var assert = new EmptyScanTests().ScannedEntityControllers_MeetTheFloor;

        assert.Should().Throw<Exception>();
    }

    /// <summary>Violation: overrides neither read-scope hook and is not public-cached.</summary>
    [Authorize]
    public sealed class UnscopedFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger);

    /// <summary>Compliant: declares its scope through the synchronous hook the default read hook returns.</summary>
    [Authorize]
    public sealed class ExportHookFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override Specification<ControllerConventionFixtureEntity, int>? GetExportSpecification() => null;
    }

    private abstract class FixtureScopedTests : EntityReadScopeDeclarationTestsBase
    {
        protected override IReadOnlyCollection<Assembly> TargetAssemblies =>
            [typeof(EntityReadScopeDeclarationTestsBaseTests).Assembly];

        protected override bool IncludeController(Type controller) => Fixtures.Contains(controller);
    }

    private sealed class DriftedTests : FixtureScopedTests
    {
        internal IReadOnlyCollection<string> UndeclaredControllersForTest() => [.. UndeclaredControllers()];
    }

    private sealed class ReviewedTests : FixtureScopedTests
    {
        protected override IReadOnlyCollection<string> ReviewedUnscopedControllers =>
            [typeof(UnscopedFixtureController).FullName!];

        protected override int MinimumScannedControllers => Fixtures.Length;
    }

    private sealed class StaleTests : FixtureScopedTests
    {
        protected override IReadOnlyCollection<string> ReviewedUnscopedControllers =>
        [
            typeof(UnscopedFixtureController).FullName!,
            typeof(ScopedUncachedFixtureController).FullName!,
            "MMCA.Common.Architecture.Tests.NoLongerThereController",
        ];
    }

    private sealed class EmptyScanTests : EntityReadScopeDeclarationTestsBase
    {
        // The Shared package has no controllers, so the scan is empty.
        protected override IReadOnlyCollection<Assembly> TargetAssemblies =>
            [typeof(Shared.Abstractions.Result).Assembly];
    }
}
