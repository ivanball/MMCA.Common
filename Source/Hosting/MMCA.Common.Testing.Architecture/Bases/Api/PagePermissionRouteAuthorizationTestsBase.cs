namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Route-authorization fitness function (rubric section 25) for a UI whose pages are gated by
/// capability instead of role: every routable Blazor page the subclass maps to a permission must carry
/// <c>[HasPagePermission("...")]</c> (MMCA.Common.UI) for exactly that permission and no
/// <c>[AllowAnonymous]</c>, so an admin route cannot silently regress to a bare <c>[Authorize]</c>
/// reachable by any authenticated user. It is the permission twin of
/// <see cref="RouteAuthorizationTestsBase"/>: same scan, same non-vacuity floor, same offender message
/// shape, so a module moving from role gates to permission gates swaps one base for the other.
/// <para>
/// The subclass supplies its <see cref="TargetAssembly"/>, a <see cref="RequiredPermissionFor"/> map
/// (null for a page outside the governed set: public browse pages and bare <c>[Authorize]</c>
/// self-service pages), and a <see cref="MinimumGovernedPages"/> floor. Naming the permission per page,
/// rather than one value for the assembly, is deliberate: a module's admin pages usually need different
/// capabilities (manage products, moderate reviews), and the test then pins which one each page states.
/// A page may carry other authorize attributes as well; ASP.NET Core enforces all of them.
/// </para>
/// <para>
/// The attribute is detected by full-name reflection, keeping this package free of an MMCA.Common.UI
/// reference (see the csproj note).
/// </para>
/// </summary>
public abstract class PagePermissionRouteAuthorizationTestsBase
{
    /// <summary>The module UI assembly whose routable pages are scanned.</summary>
    protected abstract Assembly TargetAssembly { get; }

    /// <summary>
    /// The permission a routable page must require, or <see langword="null"/> when the page is not
    /// governed by this rule.
    /// </summary>
    /// <param name="pageType">A routable page component type from <see cref="TargetAssembly"/>.</param>
    /// <returns>The required permission name, or <see langword="null"/>.</returns>
    protected abstract string? RequiredPermissionFor(Type pageType);

    /// <summary>
    /// Minimum number of governed pages the scan must discover: a non-vacuity guard, so a moved
    /// namespace or renamed page cannot let the gate pass without checking anything. Override in the
    /// subclass to the repo's known count so a removed governed page is caught.
    /// </summary>
    protected virtual int MinimumGovernedPages => 1;

    [Fact]
    public void GovernedPages_RequireDeclaredPermission()
    {
        var offenders = TargetAssembly.LoadableTypes
            .Where(PageAttributeReflection.IsRoutablePage)
            .Select(t => (Page: t, Permission: RequiredPermissionFor(t)))
            .Where(p => p.Permission is not null
                && (!RequiresPermission(p.Page, p.Permission) || PageAttributeReflection.AllowsAnonymous(p.Page)))
            .Select(p => PageAttributeReflection.AllowsAnonymous(p.Page)
                ? $"{p.Page.FullName} [{PageAttributeReflection.Routes(p.Page)}] carries [AllowAnonymous]"
                : $"{p.Page.FullName} [{PageAttributeReflection.Routes(p.Page)}] needs [HasPagePermission(\"{p.Permission}\")]")
            .ToList();

        offenders.Should().BeEmpty(
            "every governed page must keep its [HasPagePermission] gate (rubric section 25) and carry no [AllowAnonymous], which overrides every [Authorize], so it cannot regress to a route any authenticated or anonymous user can reach; regressed: {0}",
            string.Join("; ", offenders));
    }

    [Fact]
    public void GovernedPageSet_IsNotEmpty()
    {
        // Guard the guard: a map that matches nothing would let the assertion above pass vacuously.
        var count = TargetAssembly.LoadableTypes
            .Count(t => PageAttributeReflection.IsRoutablePage(t) && RequiredPermissionFor(t) is not null);

        count.Should().BeGreaterThanOrEqualTo(
            MinimumGovernedPages,
            "the governed page set must actually be inspected (expected at least {0} routable governed page(s))",
            MinimumGovernedPages);
    }

    /// <summary>
    /// Whether one of the page's <c>HasPagePermissionAttribute</c>s requires exactly
    /// <paramref name="permission"/> (ordinal). Every instance is read, own and inherited: the attribute
    /// allows multiple instances and ASP.NET Core enforces all of them.
    /// </summary>
    /// <param name="type">The page type.</param>
    /// <param name="permission">The permission name.</param>
    /// <returns><see langword="true"/> when the page states that permission.</returns>
    protected static bool RequiresPermission(Type type, string permission) =>
        PageAttributeReflection
            .StringPropertyOf(type, PageAttributeReflection.HasPagePermissionAttributeFullName, "Permission")
            .Any(declared => string.Equals(declared, permission, StringComparison.Ordinal));
}
