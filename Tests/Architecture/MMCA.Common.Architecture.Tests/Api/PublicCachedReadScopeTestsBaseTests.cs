using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Controllers;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Architecture.Tests.ControllerConventionFixtures;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Testing.Architecture;
using static MMCA.Common.Architecture.Tests.Api.AnonymousEndpointTestsBaseTests;

namespace MMCA.Common.Architecture.Tests.Api;

/// <summary>
/// Adversarial coverage for <see cref="PublicCachedReadScopeTestsBase"/>: each assertion must FAIL on
/// the drift it claims to catch. The violating fixtures inherit <c>[PublicCachedReads]</c> from the
/// shared fixture base rather than declaring it, so they add no anonymous identifier the
/// anonymous-endpoint fixtures would have to allow-list, and inheriting the attribute is itself a shape
/// the base must catch (the attribute is <c>Inherited = true</c>). The drifted subclasses are private
/// so xUnit does not collect their inherited facts as (deliberately failing) tests of their own.
/// </summary>
public sealed class PublicCachedReadScopeTestsBaseTests
{
    [Fact]
    public void Base_Fails_WhenAPublicCachedReadsControllerOverridesEitherReadScopeHook()
    {
        var assert = new DriftedTests().PublicCachedReadControllers_DoNotScopeReadsPerCaller;

        var message = assert.Should().Throw<Exception>().Which.Message;
        message.Should().Contain(nameof(ReadScopedPublicCachedReadsFixtureController), "an override of GetReadSpecificationAsync scopes the cached reads");
        message.Should().Contain(nameof(ExportScopedPublicCachedReadsFixtureController), "GetExportSpecification is what the default read hook returns");
    }

    [Fact]
    public void Base_Reports_OnlyTheOverridingControllersThatCarryTheAttribute()
    {
        var reported = new DriftedTests().ReadScopeOverridesForTest();

        reported.Should().Equal(
            [
                typeof(ExportScopedPublicCachedReadsFixtureController).FullName!,
                typeof(ReadScopedPublicCachedReadsFixtureController).FullName!,
            ],
            "a [PublicCachedReads] controller that leaves both hooks alone is fine, and a scoped controller without the attribute is not cached");
    }

    [Fact]
    public void Base_Accepts_AReviewedOverride()
    {
        var reviewed = new ReviewedTests();

        var assert = () =>
        {
            reviewed.PublicCachedReadControllers_DoNotScopeReadsPerCaller();
            reviewed.ReviewedReadScopeOverrides_HaveNoStaleEntries();
            reviewed.ScannedPublicCachedReadControllers_MeetTheFloor();
        };

        assert.Should().NotThrow("a reviewed role-only scope is what the list is for");
    }

    [Fact]
    public void Base_Fails_WhenAReviewedEntryIsStale()
    {
        var assert = new StaleTests().ReviewedReadScopeOverrides_HaveNoStaleEntries;

        assert.Should().Throw<Exception>().Which.Message.Should().Contain("NoLongerScoped");
    }

    [Fact]
    public void Base_Fails_WhenNothingWasScanned()
    {
        var assert = new EmptyScanTests().ScannedPublicCachedReadControllers_MeetTheFloor;

        assert.Should().Throw<Exception>();
    }

    /// <summary>Violation: inherits <c>[PublicCachedReads]</c> and scopes reads through the asynchronous hook.</summary>
    public sealed class ReadScopedPublicCachedReadsFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : PublicCachedReadsFixtureControllerBase(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(null);
    }

    /// <summary>Violation: inherits <c>[PublicCachedReads]</c> and scopes reads through the synchronous hook.</summary>
    public sealed class ExportScopedPublicCachedReadsFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : PublicCachedReadsFixtureControllerBase(queryService, logger)
    {
        protected override Specification<ControllerConventionFixtureEntity, int>? GetExportSpecification() => null;
    }

    /// <summary>Compliant: scopes reads, but carries no <c>[PublicCachedReads]</c>, so nothing is shared-cached.</summary>
    [Authorize]
    public sealed class ScopedUncachedFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(User.Identity?.IsAuthenticated == true
                ? null
                : new InlineSpecification<ControllerConventionFixtureEntity, int>(_ => false));
    }

    private sealed class DriftedTests : PublicCachedReadScopeTestsBase
    {
        protected override IReadOnlyCollection<Assembly> TargetAssemblies =>
            [typeof(PublicCachedReadScopeTestsBaseTests).Assembly];

        internal IReadOnlyCollection<string> ReadScopeOverridesForTest() => [.. ReadScopeOverrides()];
    }

    private sealed class ReviewedTests : PublicCachedReadScopeTestsBase
    {
        protected override IReadOnlyCollection<Assembly> TargetAssemblies =>
            [typeof(PublicCachedReadScopeTestsBaseTests).Assembly];

        protected override IReadOnlyCollection<string> ReviewedReadScopeOverrides =>
        [
            typeof(ReadScopedPublicCachedReadsFixtureController).FullName!,
            typeof(ExportScopedPublicCachedReadsFixtureController).FullName!,
        ];

        // The two compliant fixtures in AnonymousEndpointTestsBaseTests plus the two violating ones.
        protected override int MinimumScannedControllers => 4;
    }

    private sealed class StaleTests : PublicCachedReadScopeTestsBase
    {
        protected override IReadOnlyCollection<Assembly> TargetAssemblies =>
            [typeof(PublicCachedReadScopeTestsBaseTests).Assembly];

        protected override IReadOnlyCollection<string> ReviewedReadScopeOverrides =>
            ["MMCA.Common.Architecture.Tests.NoLongerScopedController"];
    }

    private sealed class EmptyScanTests : PublicCachedReadScopeTestsBase
    {
        // The Shared package has no controllers, so the scan is empty.
        protected override IReadOnlyCollection<Assembly> TargetAssemblies =>
            [typeof(Shared.Abstractions.Result).Assembly];
    }
}
