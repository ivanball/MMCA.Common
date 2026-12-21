using System.Globalization;
using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Controllers;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Architecture.Tests.ControllerConventionFixtures;
using MMCA.Common.Domain.Specifications;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Api.ReadScope;

/// <summary>
/// Adversarial coverage for the caller-read requirement of <see cref="EntityReadScopeDeclarationTestsBase"/>
/// (gaps wave 2026-12-21, item 22): a read-scope override counts as a declared scope only when its body,
/// or a method of the same controller it calls (compiler-generated code and expression trees included),
/// reads the caller: the controller's <c>User</c> or <c>HttpContext</c>, <c>ICurrentUserService</c>,
/// <c>ITenantContext</c> or an <c>IEntityScopeProvider</c>. A call to the base hook is not a caller
/// read. An override that reads nothing about the caller gives every caller the same rows, so it fails
/// the gate until it is a reviewed entry in <c>ReviewedUnscopedControllers</c>. The scan is narrowed to
/// the fixtures named here; the subclasses are private so xUnit does not collect their inherited facts.
/// The shapes of cases (f) to (j) live in the <c>CallerShapes</c> part of this class.
/// </summary>
public sealed partial class EntityReadScopeCallerReadTests
{
    /// <summary>The round-one shapes: cases (a) to (d).</summary>
    private static readonly Type[] CoreShapes =
    [
        typeof(OrderingOnlyReadScopeFixtureController),
        typeof(CurrentUserReadScopeFixtureController),
        typeof(PrivateHelperReadScopeFixtureController),
        typeof(TenantOnlyReadScopeFixtureController),
    ];

    /// <summary>
    /// Every shape: cases (a) to (d), (f) to (j), (l) to (n), the consumer accessor read under the
    /// defaults, and the separate-helper known limit.
    /// </summary>
    private static readonly Type[] AllShapes =
    [
        .. CoreShapes,
        typeof(ExpressionTreeReadScopeFixtureController),
        typeof(AsyncCurrentUserReadScopeFixtureController),
        typeof(ScopeProviderReadScopeFixtureController),
        typeof(BaseOnlyReadScopeFixtureController),
        typeof(BaseOnlyExportScopeFixtureController),
        typeof(RequestHeaderReadScopeFixtureController),
        typeof(HttpContextAccessorReadScopeFixtureController),
        typeof(ClaimsPrincipalReadScopeFixtureController),
        typeof(CustomAccessorReadScopeFixtureController),
        typeof(StaticHelperReadScopeFixtureController),
    ];

    // Case (a).
    [Fact]
    public void Base_Fails_WhenAReadScopeOverrideReadsNothingAboutTheCaller()
    {
        var assert = new CallerReadTests(AllShapes).EntityControllers_DeclareTheirReadScope;

        assert.Should().Throw<Exception>().Which.Message.Should().Contain(
            nameof(OrderingOnlyReadScopeFixtureController),
            "an override that only orders the rows reads nothing about the caller, so every caller gets the same rows");
    }

    // Every shape together under the default caller sources: exactly the overrides that read no default
    // caller source in the controller itself are undeclared.
    [Fact]
    public void Base_Reports_OnlyTheOverrideThatReadsNothingAboutTheCaller()
    {
        var reported = new CallerReadTests(AllShapes).UndeclaredControllersForTest();

        reported.Should().Equal(
            new[]
            {
                typeof(OrderingOnlyReadScopeFixtureController).FullName!,
                typeof(BaseOnlyReadScopeFixtureController).FullName!,
                typeof(BaseOnlyExportScopeFixtureController).FullName!,
                typeof(CustomAccessorReadScopeFixtureController).FullName!,
                typeof(StaticHelperReadScopeFixtureController).FullName!,
            }.Order(StringComparer.Ordinal),
            "an override that reads the current user (directly, after an await, through a private helper or inside an expression tree), the tenant context, a scope provider, the request, an IHttpContextAccessor or a ClaimsPrincipal declares a scope; one that orders only, only calls the base hook, reads a consumer accessor not yet in CallerSources, or leaves the read to a separate helper type does not");
    }

    // Case (b).
    [Fact]
    public void Base_Accepts_AnOverrideThatReadsTheCurrentUser() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().NotContain(
            typeof(CurrentUserReadScopeFixtureController).FullName!,
            "the override reads ICurrentUserService");

    // Case (c).
    [Fact]
    public void Base_Accepts_AnOverrideThatReadsTheCallerThroughAPrivateMethod() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().NotContain(
            typeof(PrivateHelperReadScopeFixtureController).FullName!,
            "the override calls a private method of the same controller that reads the controller's User");

    // Case (d).
    [Fact]
    public void Base_Accepts_AnOverrideThatReadsOnlyTheTenantContext() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().NotContain(
            typeof(TenantOnlyReadScopeFixtureController).FullName!,
            "the override reads ITenantContext, which is a caller source");

    // Case (e).
    [Fact]
    public void Base_Accepts_AnOrderingOnlyOverride_WhenItIsReviewed()
    {
        var reviewed = new ReviewedTests(CoreShapes, typeof(OrderingOnlyReadScopeFixtureController));

        var assert = () =>
        {
            reviewed.EntityControllers_DeclareTheirReadScope();
            reviewed.ReviewedUnscopedControllers_HaveNoStaleEntries();
            reviewed.ScannedEntityControllers_MeetTheFloor();
        };

        assert.Should().NotThrow(
            "an override that reads nothing about the caller is exactly what a reviewed entry is for, and that entry is not stale while the override still reads nothing");
    }

    // Case (f).
    [Fact]
    public void Base_Accepts_AnOverrideWhoseOnlyCallerReadIsInsideAnExpressionTree() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().NotContain(
            typeof(ExpressionTreeReadScopeFixtureController).FullName!,
            "x => x.CreatedBy == currentUser.UserId reads the current user as a member reference inside the expression tree, the most common real shape");

    // Case (g).
    [Fact]
    public void Base_Accepts_AnAsyncOverrideThatReadsTheCurrentUserAfterAnAwait() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().NotContain(
            typeof(AsyncCurrentUserReadScopeFixtureController).FullName!,
            "the read sits in the compiler-generated state machine of the override, which counts as the override's own body");

    // Case (h).
    [Fact]
    public void Base_Accepts_AnOverrideThatReadsTheCallerThroughAnInjectedScopeProvider() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().NotContain(
            typeof(ScopeProviderReadScopeFixtureController).FullName!,
            "an IEntityScopeProvider is a caller source");

    // Case (i).
    [Fact]
    public void Base_Fails_WhenAReadOverrideOnlyCallsTheBaseHookAndAddsOrdering() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().Contain(
            typeof(BaseOnlyReadScopeFixtureController).FullName!,
            "the base hook is not a caller source, so an override that only calls it and orders is judged as no override, and its entity has no scope provider, it is not public and not reviewed");

    // Case (j).
    [Fact]
    public void Base_Fails_WhenAnExportOverrideOnlyCallsTheBaseHookAndAddsOrdering() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().Contain(
            typeof(BaseOnlyExportScopeFixtureController).FullName!,
            "the same holds for the synchronous hook: wrapping base.GetExportSpecification() in ordering reads nothing about the caller");

    // Case (k): pins the stale check for an entry whose override reads the caller.
    [Fact]
    public void Base_ReportsAsStale_AReviewedEntryWhoseOverrideReadsTheCaller()
    {
        var assert = new ReviewedTests(CoreShapes, typeof(CurrentUserReadScopeFixtureController))
            .ReviewedUnscopedControllers_HaveNoStaleEntries;

        assert.Should().Throw<Exception>().Which.Message.Should().Contain(
            nameof(CurrentUserReadScopeFixtureController),
            "a controller whose override reads the caller declares a scope, so a review entry for it is stale");
    }

    // The caller sources are a property of the base with a default, so a consumer can add its own.
    // The member does not exist yet; it is reached by name.
    [Fact]
    public void Base_ExposesOverridableCallerSources_WithTheFrameworkDefaults()
    {
        var property = typeof(EntityReadScopeDeclarationTestsBase).GetProperty(
            "CallerSources",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        property.Should().NotBeNull("the set of caller sources is a property of the base, so a consumer can extend it");
        property!.GetMethod.Should().NotBeNull();
        property.GetMethod!.IsVirtual.Should().BeTrue("a consumer overrides the default to add its own caller accessor");

        var defaults = (property.GetValue(new CallerReadTests(AllShapes)) as IEnumerable<string>)?.ToList();

        defaults.Should().NotBeNull("the caller sources are named by string, keeping the package free of ASP.NET references");
        defaults.Should().Contain(entry => entry.Contains("ICurrentUserService", StringComparison.Ordinal));
        defaults.Should().Contain(entry => entry.Contains("ITenantContext", StringComparison.Ordinal));
        defaults.Should().Contain(entry => entry.Contains("IEntityScopeProvider", StringComparison.Ordinal));
        defaults.Should().Contain(entry => entry.Contains("User", StringComparison.Ordinal)
            && !entry.Contains("ICurrentUserService", StringComparison.Ordinal));
        defaults.Should().Contain(entry => entry.Contains("HttpContext", StringComparison.Ordinal));
    }

    /// <summary>Orders the rows newest first and filters nothing.</summary>
    public sealed class NewestFirstFixtureSpecification : QuerySpecification<ControllerConventionFixtureEntity, int>
    {
        public NewestFirstFixtureSpecification() => AddOrderBy(entity => entity.Id, descending: true);

        public override Expression<Func<ControllerConventionFixtureEntity, bool>> Criteria => _ => true;
    }

    /// <summary>Case (a), violation: overrides the read hook with an ordering-only specification and reads nothing about the caller.</summary>
    [Authorize]
    public sealed class OrderingOnlyReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(new NewestFirstFixtureSpecification());
    }

    /// <summary>Case (b), compliant: scopes the rows to the current user's own.</summary>
    [Authorize]
    public sealed class CurrentUserReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger,
        ICurrentUserService currentUser)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken)
        {
            var userId = currentUser.UserId;
            Specification<ControllerConventionFixtureEntity, int> scope = userId is { } owner
                ? new OwnedByUserSpecification<ControllerConventionFixtureEntity, int>(owner)
                : new InlineSpecification<ControllerConventionFixtureEntity, int>(_ => false);
            return ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(scope);
        }
    }

    /// <summary>Case (c), compliant: the override delegates to a private method that reads the controller's User.</summary>
    [Authorize]
    public sealed class PrivateHelperReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(CallerRows());

        private Specification<ControllerConventionFixtureEntity, int> CallerRows() =>
            int.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var owner)
                ? new OwnedByUserSpecification<ControllerConventionFixtureEntity, int>(owner)
                : new InlineSpecification<ControllerConventionFixtureEntity, int>(_ => false);
    }

    /// <summary>Case (d), compliant: the override reads only the tenant context.</summary>
    [Authorize]
    public sealed class TenantOnlyReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger,
        ITenantContext tenantContext)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(tenantContext.IsResolved
                ? null
                : new InlineSpecification<ControllerConventionFixtureEntity, int>(_ => false));
    }

    /// <summary>The base over this test assembly, scanning only the given fixture controllers.</summary>
    private abstract class FixtureScopedTests(Type[] scope) : EntityReadScopeDeclarationTestsBase
    {
        protected override IReadOnlyCollection<Assembly> TargetAssemblies =>
            [typeof(EntityReadScopeCallerReadTests).Assembly];

        /// <summary>The fixture controllers the scan includes.</summary>
        protected Type[] Scope { get; } = scope;

        protected override bool IncludeController(Type controller) => Scope.Contains(controller);
    }

    private sealed class CallerReadTests(Type[] scope) : FixtureScopedTests(scope)
    {
        internal IReadOnlyCollection<string> UndeclaredControllersForTest() => [.. UndeclaredControllers()];
    }

    /// <summary>One reviewed entry over a fixture scope, with the scope's size as the floor.</summary>
    private sealed class ReviewedTests(Type[] scope, Type reviewed) : FixtureScopedTests(scope)
    {
        protected override IReadOnlyCollection<string> ReviewedUnscopedControllers => [reviewed.FullName!];

        protected override int MinimumScannedControllers => Scope.Length;
    }
}
