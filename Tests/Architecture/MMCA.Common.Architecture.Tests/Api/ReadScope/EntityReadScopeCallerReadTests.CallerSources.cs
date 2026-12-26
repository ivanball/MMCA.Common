using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Controllers;
using MMCA.Common.Application.Interfaces.Mapping;
using MMCA.Common.Architecture.Tests.ControllerConventionFixtures;
using MMCA.Common.Domain.Specifications;

namespace MMCA.Common.Architecture.Tests.Api.ReadScope;

// The caller sources as a consumer meets them: a consumer-added accessor (reported with the defaults,
// accepted once listed), one shape per later default (the request, the controller's HttpContext,
// IHttpContextAccessor, an injected ClaimsPrincipal), and the known limit: a read made only inside a separate helper type is not seen.
public sealed partial class EntityReadScopeCallerReadTests
{
    [Fact]
    public void Base_Accepts_AnOverrideThatReadsAConsumerAddedCallerSource()
    {
        new CustomSourceDefaultTests().UndeclaredControllersForTest().Should().Contain(
            typeof(CustomAccessorReadScopeFixtureController).FullName!,
            "by default a consumer's own caller accessor is not a caller source");
        new CustomSourceTests().UndeclaredControllersForTest().Should().NotContain(
            typeof(CustomAccessorReadScopeFixtureController).FullName!,
            "the subclass added its accessor to CallerSources");
    }

    // Case (l).
    [Fact]
    public void Base_Accepts_AnOverrideThatReadsOnlyTheRequest() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().NotContain(
            typeof(RequestHeaderReadScopeFixtureController).FullName!,
            "ControllerBase.Request is a default caller source");

    // Case (m).
    [Fact]
    public void Base_Accepts_AnOverrideThatReadsOnlyAnInjectedHttpContextAccessor() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().NotContain(
            typeof(HttpContextAccessorReadScopeFixtureController).FullName!,
            "IHttpContextAccessor is a default caller source");

    // Case (n).
    [Fact]
    public void Base_Accepts_AnOverrideThatReadsOnlyAnInjectedClaimsPrincipal() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().NotContain(
            typeof(ClaimsPrincipalReadScopeFixtureController).FullName!,
            "ClaimsPrincipal is a default caller source");

    // Case (o).
    [Fact]
    public void Base_Accepts_AnOverrideThatReadsOnlyTheControllersHttpContext() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().NotContain(
            typeof(HttpContextReadScopeFixtureController).FullName!,
            "ControllerBase.HttpContext is a default caller source");

    // Known limit, pinned.
    [Fact]
    public void Base_Reports_ACallerReadMadeOnlyInsideASeparateHelperType_UntilItIsACallerSourceOrReadInTheController() =>
        new CallerReadTests(AllShapes).UndeclaredControllersForTest().Should().Contain(
            typeof(StaticHelperReadScopeFixtureController).FullName!,
            "the scan follows the override into methods of the same controller only, so a caller read made inside a separate helper type is not seen; the way out is to add the helper type to CallerSources or to read the caller in the controller and pass it in");

    /// <summary>A consumer's own caller accessor.</summary>
    public interface IFixtureCallerAccessor
    {
        int CallerId { get; }
    }

    /// <summary>Reads the caller only through a consumer-defined accessor.</summary>
    [Authorize]
    public sealed class CustomAccessorReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger,
        IFixtureCallerAccessor caller)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(
                new OwnedByUserSpecification<ControllerConventionFixtureEntity, int>(caller.CallerId));
    }

    /// <summary>Case (l), compliant: reads the caller only from a request header.</summary>
    [Authorize]
    public sealed class RequestHeaderReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(
                OwnerOrNothing(Request.Headers["X-Fixture-Owner"].ToString()));
    }

    /// <summary>
    /// Case (o), compliant: reads the caller only through the controller's own <c>HttpContext</c>. The
    /// request is taken from it, not from the controller, so no other default caller source is named.
    /// </summary>
    [Authorize]
    public sealed class HttpContextReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(
                OwnerOrNothing(HttpContext.Request.Headers["X-Fixture-Owner"].ToString()));
    }

    /// <summary>Case (m), compliant: reads the caller only through an injected <c>IHttpContextAccessor</c>.</summary>
    [Authorize]
    public sealed class HttpContextAccessorReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger,
        IHttpContextAccessor accessor)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(
                OwnerOrNothing(accessor.HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value));
    }

    /// <summary>Case (n), compliant: reads the caller only through an injected <c>ClaimsPrincipal</c>.</summary>
    [Authorize]
    public sealed class ClaimsPrincipalReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger,
        ClaimsPrincipal principal)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(
                OwnerOrNothing(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value));
    }

    /// <summary>Known limit: the override reads nothing itself; a separate helper type reads the caller.</summary>
    [Authorize]
    public sealed class StaticHelperReadScopeFixtureController(
        IEntityQueryService<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int> queryService,
        ILogger<EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>> logger)
        : EntityControllerBase<ControllerConventionFixtureEntity, ControllerConventionFixtureDto, int>(queryService, logger)
    {
        protected override ValueTask<Specification<ControllerConventionFixtureEntity, int>?> GetReadSpecificationAsync(
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<Specification<ControllerConventionFixtureEntity, int>?>(FixtureScopeHelper.RowsFor(ClaimTypes.NameIdentifier));
    }

    /// <summary>The helper the known-limit controller calls: it reads the ambient principal itself.</summary>
    public static class FixtureScopeHelper
    {
        public static Specification<ControllerConventionFixtureEntity, int> RowsFor(string claimType) =>
            OwnerOrNothing((Thread.CurrentPrincipal as ClaimsPrincipal)?.FindFirst(claimType)?.Value);
    }

    /// <summary>The owner's rows when the value parses as a user id, otherwise none.</summary>
    private static Specification<ControllerConventionFixtureEntity, int> OwnerOrNothing(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var owner)
            ? new OwnedByUserSpecification<ControllerConventionFixtureEntity, int>(owner)
            : new InlineSpecification<ControllerConventionFixtureEntity, int>(_ => false);

    private sealed class CustomSourceDefaultTests() : FixtureScopedTests([typeof(CustomAccessorReadScopeFixtureController)])
    {
        internal IReadOnlyCollection<string> UndeclaredControllersForTest() => [.. UndeclaredControllers()];
    }

    private sealed class CustomSourceTests() : FixtureScopedTests([typeof(CustomAccessorReadScopeFixtureController)])
    {
        protected override IReadOnlyCollection<string> CallerSources =>
            [.. base.CallerSources, typeof(IFixtureCallerAccessor).FullName!];

        internal IReadOnlyCollection<string> UndeclaredControllersForTest() => [.. UndeclaredControllers()];
    }
}
