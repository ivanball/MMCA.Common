using System.Reflection.Emit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using MMCA.Common.Testing.Architecture;
using MMCA.Common.UI.Authorization;

namespace MMCA.Common.Architecture.Tests.Api;

/// <summary>
/// Coverage for <see cref="PagePermissionRouteAuthorizationTestsBase"/>, the permission twin of
/// <see cref="RouteAuthorizationTestsBase"/>. The fixture pages carry the real
/// <see cref="HasPagePermissionAttribute"/> (MMCA.Common.UI, already referenced here), so the base's
/// full-name match is exercised against the type consumers use. They are emitted into their own runtime
/// assembly rather than declared in this one: <c>PermissionCoverageRuleTests</c> and
/// <c>AnonymousEndpointTestsBaseTests</c> scan this whole test assembly for <c>[HasPagePermission]</c> and
/// <c>[AllowAnonymous]</c>, and a static fixture would change their counts. The probe subclass is private
/// so xUnit does not collect its inherited facts as tests of their own.
/// </summary>
public sealed class PagePermissionRouteAuthorizationTestsBaseTests
{
    private const string ManageProductsPermission = "catalog:products:manage";
    private const string ModerateReviewsPermission = "catalog:reviews:moderate";

    // 1. Matching permission passes.
    [Fact]
    public void GovernedPage_WithTheMappedPermission_Passes()
    {
        var assert = Probe.For((Pages.ManageProducts, ManageProductsPermission)).GovernedPages_RequireDeclaredPermission;

        assert.Should().NotThrow("the page carries [HasPagePermission] for exactly the mapped permission");
    }

    // 2. A different permission fails and the message names page, route and expected permission.
    [Fact]
    public void GovernedPage_WithADifferentPermission_Fails_NamingPageRouteAndPermission()
    {
        var assert = Probe.For((Pages.ModerateReviews, ManageProductsPermission)).GovernedPages_RequireDeclaredPermission;

        assert.Should().Throw<Exception>()
            .Which.Message.Should().Contain(Pages.ModerateReviews.FullName)
            .And.Contain("/fixture/moderate-reviews")
            .And.Contain(ManageProductsPermission)
            .And.Contain("needs [HasPagePermission(");
    }

    // 3. A bare [Authorize] or a role-only [Authorize] is not a permission gate.
    [Fact]
    public void GovernedPage_WithOnlyBareAuthorize_Fails()
    {
        var assert = Probe.For((Pages.BareAuthorize, ManageProductsPermission)).GovernedPages_RequireDeclaredPermission;

        assert.Should().Throw<Exception>()
            .Which.Message.Should().Contain(Pages.BareAuthorize.FullName).And.Contain(ManageProductsPermission);
    }

    [Fact]
    public void GovernedPage_WithOnlyARoleGate_Fails()
    {
        var assert = Probe.For((Pages.AdminRole, ManageProductsPermission)).GovernedPages_RequireDeclaredPermission;

        assert.Should().Throw<Exception>()
            .Which.Message.Should().Contain(Pages.AdminRole.FullName).And.Contain(ManageProductsPermission);
    }

    // 4. [AllowAnonymous] overrides every [Authorize], so the right permission is not enough.
    [Fact]
    public void GovernedPage_WithThePermissionAndAllowAnonymous_Fails()
    {
        var assert = Probe.For((Pages.PermissionButAnonymous, ManageProductsPermission)).GovernedPages_RequireDeclaredPermission;

        assert.Should().Throw<Exception>()
            .Which.Message.Should().Contain(Pages.PermissionButAnonymous.FullName)
            .And.Contain("/fixture/permission-but-anonymous")
            .And.Contain("carries [AllowAnonymous]");
    }

    // 5. Every instance is read, own and inherited.
    [Fact]
    public void GovernedPage_WithSeveralPermissions_OneMatching_Passes()
    {
        var assert = Probe.For((Pages.MultiPermission, ManageProductsPermission)).GovernedPages_RequireDeclaredPermission;

        assert.Should().NotThrow("one of the page's [HasPagePermission] instances names the mapped permission");
    }

    [Fact]
    public void GovernedPage_InheritingThePermission_Passes()
    {
        var assert = Probe.For((Pages.InheritedPermission, ManageProductsPermission)).GovernedPages_RequireDeclaredPermission;

        assert.Should().NotThrow("[HasPagePermission] is inherited and ASP.NET Core enforces the inherited instance");
    }

    // 6. Ordinal comparison.
    [Fact]
    public void GovernedPage_WithThePermissionInADifferentCase_Fails()
    {
        var assert = Probe.For((Pages.DifferentCase, ManageProductsPermission)).GovernedPages_RequireDeclaredPermission;

        assert.Should().Throw<Exception>()
            .Which.Message.Should().Contain(Pages.DifferentCase.FullName);
    }

    // 7. Ungoverned and non-routable types are out of scope.
    [Fact]
    public void PageMappedToNull_IsIgnored_EvenWithNoAttribute()
    {
        var assert = Probe.For((Pages.Unattributed, null), (Pages.BareAuthorize, null))
            .GovernedPages_RequireDeclaredPermission;

        assert.Should().NotThrow("a page the map returns null for is outside the governed set");
    }

    [Fact]
    public void NonRoutableType_IsIgnored_EvenWhenMapped()
    {
        var assert = Probe.For((Pages.NonRoutable, ManageProductsPermission), (Pages.PermissionGatedBase, ModerateReviewsPermission))
            .GovernedPages_RequireDeclaredPermission;

        assert.Should().NotThrow("only types carrying [Route] are scanned");
    }

    // 8. Non-vacuity floor.
    [Fact]
    public void GovernedPageSet_BelowTheFloor_Fails()
    {
        // Three mapped types, but only one is a routable page with a permission: null and non-routable do not count.
        var assert = Probe.For(
                minimum: 2,
                (Pages.ManageProducts, ManageProductsPermission),
                (Pages.NonRoutable, ManageProductsPermission),
                (Pages.Unattributed, null))
            .GovernedPageSet_IsNotEmpty;

        assert.Should().Throw<Exception>()
            .Which.Message.Should().Contain("at least 2 routable governed page(s)");
    }

    [Fact]
    public void GovernedPageSet_WithNoGovernedPage_FailsTheDefaultFloor()
    {
        var assert = Probe.For((Pages.Unattributed, null)).GovernedPageSet_IsNotEmpty;

        assert.Should().Throw<Exception>();
    }

    [Fact]
    public void GovernedPageSet_AtTheFloor_Passes()
    {
        var assert = Probe.For(
                minimum: 2,
                (Pages.ManageProducts, ManageProductsPermission),
                (Pages.BareAuthorize, ModerateReviewsPermission))
            .GovernedPageSet_IsNotEmpty;

        assert.Should().NotThrow("the floor counts governed routable pages, whether or not they pass the permission check");
    }

    // 9. RequiresPermission direct cases.
    [Theory]
    [InlineData(nameof(Pages.ManageProducts), ManageProductsPermission, true)]
    [InlineData(nameof(Pages.ModerateReviews), ManageProductsPermission, false)]
    [InlineData(nameof(Pages.MultiPermission), ManageProductsPermission, true)]
    [InlineData(nameof(Pages.MultiPermission), ModerateReviewsPermission, true)]
    [InlineData(nameof(Pages.InheritedPermission), ManageProductsPermission, true)]
    [InlineData(nameof(Pages.PermissionGatedBase), ManageProductsPermission, true)]
    [InlineData(nameof(Pages.DifferentCase), ManageProductsPermission, false)]
    [InlineData(nameof(Pages.BareAuthorize), ManageProductsPermission, false)]
    [InlineData(nameof(Pages.AdminRole), ManageProductsPermission, false)]
    [InlineData(nameof(Pages.Unattributed), ManageProductsPermission, false)]
    [InlineData(nameof(Pages.PermissionButAnonymous), ManageProductsPermission, true)]
    public void RequiresPermission_MatchesAnyInstanceOrdinally(string page, string permission, bool expected) =>
        Probe.Requires(Pages.Named(page), permission).Should().Be(expected);

    [Fact]
    public void FixtureAssembly_HoldsEveryFixturePage() =>
        Pages.Assembly.GetTypes().Should().HaveCount(11, "the emitted assembly is the probe's whole scan surface");

    /// <summary>The fixture pages, emitted once into a runtime assembly the probe scans.</summary>
    private static class Pages
    {
        private static readonly ModuleBuilder Module = AssemblyBuilder
            .DefineDynamicAssembly(new AssemblyName("PagePermissionRouteFixtures"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("PagePermissionRouteFixtures");

        public static readonly Type ManageProducts =
            Page(nameof(ManageProducts), Route("/fixture/manage-products"), Permission(ManageProductsPermission));

        public static readonly Type ModerateReviews =
            Page(nameof(ModerateReviews), Route("/fixture/moderate-reviews"), Permission(ModerateReviewsPermission));

        public static readonly Type BareAuthorize = Page(nameof(BareAuthorize), Route("/fixture/bare-authorize"), Authorize());

        public static readonly Type AdminRole = Page(nameof(AdminRole), Route("/fixture/admin-role"), Authorize(roles: "Admin"));

        public static readonly Type PermissionButAnonymous = Page(
            nameof(PermissionButAnonymous),
            Route("/fixture/permission-but-anonymous"),
            Permission(ManageProductsPermission),
            Attribute<AllowAnonymousAttribute>());

        public static readonly Type MultiPermission = Page(
            nameof(MultiPermission),
            Route("/fixture/multi-permission"),
            Permission(ModerateReviewsPermission),
            Permission(ManageProductsPermission));

        // Not routable itself: the derived page states the route and inherits the permission.
        public static readonly Type PermissionGatedBase = Define(
            nameof(PermissionGatedBase),
            TypeAttributes.Public | TypeAttributes.Abstract,
            parent: null,
            Permission(ManageProductsPermission));

        public static readonly Type InheritedPermission = Define(
            nameof(InheritedPermission),
            TypeAttributes.Public | TypeAttributes.Sealed,
            PermissionGatedBase,
            Route("/fixture/inherited-permission"));

        public static readonly Type DifferentCase =
            Page(nameof(DifferentCase), Route("/fixture/different-case"), Permission("Catalog:Products:Manage"));

        public static readonly Type Unattributed = Page(nameof(Unattributed), Route("/fixture/unattributed"));

        public static readonly Type NonRoutable = Page(nameof(NonRoutable), Permission(ModerateReviewsPermission));

        public static Assembly Assembly => Module.Assembly;

        public static Type Named(string name) =>
            Assembly.GetType($"Fixture.Pages.{name}Page", throwOnError: true)!;

        private static Type Page(string name, params CustomAttributeBuilder[] attributes) =>
            Define(name, TypeAttributes.Public | TypeAttributes.Sealed, parent: null, attributes);

        private static Type Define(string name, TypeAttributes attributes, Type? parent, params CustomAttributeBuilder[] custom)
        {
            var builder = Module.DefineType($"Fixture.Pages.{name}Page", attributes, parent);
            foreach (var attribute in custom)
            {
                builder.SetCustomAttribute(attribute);
            }

            return builder.CreateType();
        }

        private static CustomAttributeBuilder Route(string template) =>
            new(typeof(RouteAttribute).GetConstructor([typeof(string)])!, [template]);

        private static CustomAttributeBuilder Permission(string permission) =>
            new(typeof(HasPagePermissionAttribute).GetConstructor([typeof(string)])!, [permission]);

        private static CustomAttributeBuilder Authorize(string? roles = null) =>
            roles is null
                ? Attribute<AuthorizeAttribute>()
                : new(
                    typeof(AuthorizeAttribute).GetConstructor(Type.EmptyTypes)!,
                    [],
                    [typeof(AuthorizeAttribute).GetProperty(nameof(AuthorizeAttribute.Roles))!],
                    [roles]);

        private static CustomAttributeBuilder Attribute<TAttribute>()
            where TAttribute : Attribute =>
            new(typeof(TAttribute).GetConstructor(Type.EmptyTypes)!, []);
    }

    private sealed class Probe(IReadOnlyDictionary<Type, string?> map, int minimum) : PagePermissionRouteAuthorizationTestsBase
    {
        protected override Assembly TargetAssembly => Pages.Assembly;

        protected override int MinimumGovernedPages => minimum;

        public static Probe For(params (Type Page, string? Permission)[] entries) => For(1, entries);

        public static Probe For(int minimum, params (Type Page, string? Permission)[] entries) =>
            new(entries.ToDictionary(e => e.Page, e => e.Permission), minimum);

        public static bool Requires(Type page, string permission) => RequiresPermission(page, permission);

        protected override string? RequiredPermissionFor(Type pageType) =>
            map.TryGetValue(pageType, out var permission) ? permission : null;
    }
}
