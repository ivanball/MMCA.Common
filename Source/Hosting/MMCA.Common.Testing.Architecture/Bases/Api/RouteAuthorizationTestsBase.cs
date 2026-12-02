namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Route-authorization fitness function (rubric §25): every routable Blazor page the subclass declares
/// as governed must keep its role gate (<c>[Authorize(Roles = "...")]</c>), so an admin route cannot
/// silently regress to a bare <c>[Authorize]</c> reachable by any authenticated user. Authored once
/// here and re-run as a thin subclass per module UI assembly: the subclass supplies its
/// <see cref="TargetAssembly"/>, its <see cref="RequiredRole"/> (one of the app's own role
/// constants), and its <see cref="IsGovernedPage"/> strategy (exact page names, namespace
/// suffixes, or a pinned page-name array), plus a <see cref="MinimumGovernedPages"/> non-vacuity
/// floor. Reflection-based, so it covers every current and future page matching the strategy without
/// enumerating them by hand. Deliberately anonymous pages (public browse surfaces) and bare
/// <c>[Authorize]</c> self-service pages simply must not match <see cref="IsGovernedPage"/>; the
/// protected helpers let subclasses add their own guards for those sets (e.g. "public pages stay
/// anonymous at the page level").
/// <para>
/// A governed page that also carries <c>[AllowAnonymous]</c> fails too: that attribute wins over every
/// <c>[Authorize]</c>, so the role gate would be dead.
/// </para>
/// <para>
/// Blazor's <c>RouteAttribute</c> and ASP.NET Core's <c>AuthorizeAttribute</c> and
/// <c>AllowAnonymousAttribute</c> are detected by
/// full-name reflection over the attribute instances, keeping this package free of ASP.NET
/// references (see the csproj note).
/// </para>
/// </summary>
public abstract class RouteAuthorizationTestsBase
{
    private const string RouteAttributeFullName = "Microsoft.AspNetCore.Components.RouteAttribute";
    private const string AuthorizeAttributeFullName = "Microsoft.AspNetCore.Authorization.AuthorizeAttribute";
    private const string AllowAnonymousAttributeFullName = "Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute";

    /// <summary>The module UI assembly whose routable pages are scanned.</summary>
    protected abstract Assembly TargetAssembly { get; }

    /// <summary>The exact role every governed page must require, named by the app.</summary>
    protected abstract string RequiredRole { get; }

    /// <summary>
    /// Whether a routable page belongs to the governed (role-gated) set. Subclasses pick the strategy
    /// that fits their layout: match the page's namespace exactly, match namespace suffixes, or pin
    /// individual page names when a namespace deliberately mixes governed and self-service pages.
    /// </summary>
    /// <param name="pageType">A routable page component type from <see cref="TargetAssembly"/>.</param>
    /// <returns><see langword="true"/> when the page must carry the role gate.</returns>
    protected abstract bool IsGovernedPage(Type pageType);

    /// <summary>
    /// Minimum number of governed pages the scan must discover: a non-vacuity guard, so a moved
    /// namespace or renamed page cannot let the gate pass without checking anything. Override in the
    /// subclass to the repo's known count so a removed governed page is caught.
    /// </summary>
    protected virtual int MinimumGovernedPages => 1;

    [Fact]
    public void GovernedPages_RequireDeclaredRole()
    {
        var offenders = TargetAssembly.LoadableTypes
            .Where(t => IsRoutablePage(t) && IsGovernedPage(t) && (!RequiresRole(t, RequiredRole) || AllowsAnonymous(t)))
            .Select(t => AllowsAnonymous(t) ? $"{t.FullName} [{Routes(t)}] carries [AllowAnonymous]" : $"{t.FullName} [{Routes(t)}]")
            .ToList();

        offenders.Should().BeEmpty(
            "every governed page must keep [Authorize(Roles = \"{0}\")] (rubric section 25) and carry no [AllowAnonymous], which overrides every [Authorize], so it cannot regress to a route any authenticated or anonymous user can reach; regressed: {1}",
            RequiredRole,
            string.Join("; ", offenders));
    }

    [Fact]
    public void GovernedPageSet_IsNotEmpty()
    {
        // Guard the guard: if a refactor moves the governed namespaces or renames the pinned pages,
        // IsGovernedPage would match nothing and the assertion above would pass vacuously.
        var count = TargetAssembly.LoadableTypes.Count(t => IsRoutablePage(t) && IsGovernedPage(t));

        count.Should().BeGreaterThanOrEqualTo(
            MinimumGovernedPages,
            "the governed page set must actually be inspected (expected at least {0} routable governed page(s))",
            MinimumGovernedPages);
    }

    /// <summary>Whether the type is a routable page (carries Blazor's <c>RouteAttribute</c>).</summary>
    protected static bool IsRoutablePage(Type type) => AttributesOf(type, RouteAttributeFullName).Any();

    /// <summary>
    /// Whether one of the page's <c>AuthorizeAttribute</c>s requires exactly <paramref name="role"/>
    /// (a bare <c>[Authorize]</c>, a missing attribute, or a different role all fail). Every instance
    /// is read, own and inherited: the attribute allows multiple instances and ASP.NET Core enforces all
    /// of them, so a policy-only sibling or a derived page's bare <c>[Authorize]</c> cannot hide the
    /// role gate, and reflection does not promise which instance comes first.
    /// </summary>
    protected static bool RequiresRole(Type type, string role) =>
        AttributesOf(type, AuthorizeAttributeFullName)
            .Any(authorize => string.Equals(
                authorize.GetType().GetProperty("Roles")?.GetValue(authorize) as string,
                role,
                StringComparison.Ordinal));

    /// <summary>
    /// Whether the page carries any <c>AuthorizeAttribute</c> at all: lets subclasses assert that a
    /// deliberately-public page set stays anonymous at the page level.
    /// </summary>
    protected static bool HasAuthorizeAttribute(Type type) => AttributesOf(type, AuthorizeAttributeFullName).Any();

    /// <summary>
    /// Whether the page carries ASP.NET Core's <c>AllowAnonymousAttribute</c> (own or inherited). Both
    /// Blazor's <c>AuthorizeRouteView</c> and endpoint authorization honor it over every
    /// <c>[Authorize]</c>, so a governed page carrying it is anonymous whatever its role gate says.
    /// </summary>
    private static bool AllowsAnonymous(Type type) => AttributesOf(type, AllowAnonymousAttributeFullName).Any();

    /// <summary>The page's route templates, for offender messages.</summary>
    protected static string Routes(Type type) =>
        string.Join(", ", AttributesOf(type, RouteAttributeFullName)
            .Select(a => a.GetType().GetProperty("Template")?.GetValue(a) as string));

    private static IEnumerable<object> AttributesOf(Type type, string attributeFullName) =>
        type.GetCustomAttributes(inherit: true)
            .Where(a => IsOrDerivesFrom(a.GetType(), attributeFullName));

    private static bool IsOrDerivesFrom(Type attributeType, string fullName)
    {
        for (var current = attributeType; current is not null; current = current.BaseType)
        {
            if (string.Equals(current.FullName, fullName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
