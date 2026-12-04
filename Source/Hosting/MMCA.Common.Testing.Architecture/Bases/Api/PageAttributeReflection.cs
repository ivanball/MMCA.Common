namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// The attribute reads shared by the routable-page fitness bases (<see cref="RouteAuthorizationTestsBase"/>
/// and <see cref="PagePermissionRouteAuthorizationTestsBase"/>), so the two gates cannot disagree on what a
/// route, an authorize attribute or an anonymous override is. Every attribute is matched by full type name
/// over the instance and its base types, own and inherited, which keeps this package free of ASP.NET and
/// MMCA.Common.UI references.
/// </summary>
internal static class PageAttributeReflection
{
    internal const string RouteAttributeFullName = "Microsoft.AspNetCore.Components.RouteAttribute";
    internal const string AuthorizeAttributeFullName = "Microsoft.AspNetCore.Authorization.AuthorizeAttribute";
    internal const string AllowAnonymousAttributeFullName = "Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute";
    internal const string HasPagePermissionAttributeFullName = "MMCA.Common.UI.Authorization.HasPagePermissionAttribute";

    /// <summary>Whether the type is a routable page (carries Blazor's <c>RouteAttribute</c>).</summary>
    internal static bool IsRoutablePage(Type type) => AttributesOf(type, RouteAttributeFullName).Any();

    /// <summary>Whether the page carries ASP.NET Core's <c>AllowAnonymousAttribute</c>, own or inherited.</summary>
    internal static bool AllowsAnonymous(Type type) => AttributesOf(type, AllowAnonymousAttributeFullName).Any();

    /// <summary>The page's route templates, for offender messages.</summary>
    internal static string Routes(Type type) =>
        string.Join(", ", AttributesOf(type, RouteAttributeFullName)
            .Select(a => a.GetType().GetProperty("Template")?.GetValue(a) as string));

    /// <summary>Reads one string property of every matching attribute instance on the type.</summary>
    internal static IEnumerable<string?> StringPropertyOf(Type type, string attributeFullName, string propertyName) =>
        AttributesOf(type, attributeFullName)
            .Select(attribute => attribute.GetType().GetProperty(propertyName)?.GetValue(attribute) as string);

    /// <summary>Every attribute instance on the type whose type is or derives from the named type.</summary>
    internal static IEnumerable<object> AttributesOf(Type type, string attributeFullName) =>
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
