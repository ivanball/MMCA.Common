namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Shared-cache read-scope fitness function: a controller carrying <c>[PublicCachedReads]</c> must not
/// scope its reads per caller. The attribute puts the inherited base reads behind one named output
/// cache shared by every caller, so a read scope that depends on WHO is asking (an ownership
/// specification, a per-user tenancy predicate) would store one caller's rows and serve them to the
/// next. The read scope is set by overriding <c>EntityControllerBase.GetReadSpecificationAsync</c>, or
/// <c>GetExportSpecification</c>, which the default read hook returns; an override of either on such a
/// controller fails here until it is a reviewed entry in <see cref="ReviewedReadScopeOverrides"/>.
/// <para>
/// A reviewed entry is a controller whose scope varies by ROLE only, with every elevated role in the
/// cache policy's bypass list (<c>AddPublicEndpointPolicy(name, expiration, bypassRoles, ...)</c>), so
/// the shared entry only ever holds the anonymous caller's view. A scope that varies per user belongs
/// on a controller without the attribute.
/// </para>
/// <para>
/// Authored once here and adopted as a thin subclass per architecture test project: the subclass
/// supplies its <see cref="TargetAssemblies"/>, its reviewed overrides and a
/// <see cref="MinimumScannedControllers"/> non-vacuity floor. <c>ControllerBase</c>,
/// <c>PublicCachedReadsAttribute</c> and <c>EntityControllerBase</c> are matched by full name, keeping
/// this package free of ASP.NET and API references (see the csproj note).
/// </para>
/// </summary>
public abstract class PublicCachedReadScopeTestsBase
{
    private const string ControllerBaseFullName = "Microsoft.AspNetCore.Mvc.ControllerBase";
    private const string PublicCachedReadsAttributeFullName = "MMCA.Common.API.Caching.PublicCachedReadsAttribute";
    private const string EntityControllerBaseFullName = "MMCA.Common.API.Controllers.EntityControllerBase`3";

    /// <summary>The two hooks that set the read scope: the asynchronous one and the synchronous one it defaults to.</summary>
    private static readonly string[] ReadScopeHookNames = ["GetReadSpecificationAsync", "GetExportSpecification"];

    /// <summary>The assemblies whose controllers are scanned.</summary>
    protected abstract IReadOnlyCollection<Assembly> TargetAssemblies { get; }

    /// <summary>
    /// Controllers allowed to override a read-scope hook behind <c>[PublicCachedReads]</c>, each by its
    /// type's <c>FullName</c>. Every entry is a reviewed role-only scope whose elevated roles bypass
    /// the cache; empty by default.
    /// </summary>
    protected virtual IReadOnlyCollection<string> ReviewedReadScopeOverrides => [];

    /// <summary>
    /// Minimum number of concrete <c>[PublicCachedReads]</c> controllers the scan must discover: a
    /// non-vacuity guard, so a renamed assembly or a moved attribute cannot let the check pass without
    /// inspecting anything. Override to the repo's known count.
    /// </summary>
    protected virtual int MinimumScannedControllers => 1;

    [Fact]
    public void PublicCachedReadControllers_DoNotScopeReadsPerCaller()
    {
        var offenders = ReadScopeOverrides()
            .Where(controller => !ReviewedReadScopeOverrides.Contains(controller, StringComparer.Ordinal))
            .ToList();

        offenders.Should().BeEmpty(
            "a [PublicCachedReads] controller serves its base reads from one output cache shared by every caller, so a read scope that depends on the caller would hand one caller's rows to another; override GetReadSpecificationAsync / GetExportSpecification only on a controller without the attribute, or list a reviewed role-only scope whose elevated roles bypass the cache in ReviewedReadScopeOverrides; overriding: {0}",
            string.Join("; ", offenders));
    }

    [Fact]
    public void ReviewedReadScopeOverrides_HaveNoStaleEntries()
    {
        var overriding = ReadScopeOverrides().ToHashSet(StringComparer.Ordinal);

        var stale = ReviewedReadScopeOverrides
            .Where(entry => !overriding.Contains(entry))
            .ToList();

        stale.Should().BeEmpty(
            "an entry that no longer matches a [PublicCachedReads] controller overriding a read-scope hook hides a rename behind a review that already happened; stale: {0}",
            string.Join("; ", stale));
    }

    [Fact]
    public void ScannedPublicCachedReadControllers_MeetTheFloor()
    {
        var count = PublicCachedReadControllers().Count();

        count.Should().BeGreaterThanOrEqualTo(
            MinimumScannedControllers,
            "the [PublicCachedReads] controller set must actually be inspected (expected at least {0})",
            MinimumScannedControllers);
    }

    /// <summary>
    /// The concrete controllers carrying <c>[PublicCachedReads]</c>, on the type itself or inherited
    /// from a base (the attribute is <c>Inherited = true</c>, so an inheriting controller is cached too).
    /// </summary>
    /// <returns>The scanned controller types.</returns>
    protected IEnumerable<Type> PublicCachedReadControllers() =>
        TargetAssemblies
            .SelectMany(assembly => assembly.LoadableTypes)
            .Where(type => !type.IsAbstract && IsController(type) && CarriesPublicCachedReads(type));

    /// <summary>
    /// The <c>FullName</c> of every scanned controller that overrides a read-scope hook anywhere below
    /// <c>EntityControllerBase</c> in its chain, ordered.
    /// </summary>
    /// <returns>The identifiers checked against <see cref="ReviewedReadScopeOverrides"/>.</returns>
    protected IEnumerable<string> ReadScopeOverrides() =>
        PublicCachedReadControllers()
            .Where(OverridesReadScopeHook)
            .Select(type => type.FullName!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

    private static bool IsController(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (string.Equals(current.FullName, ControllerBaseFullName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CarriesPublicCachedReads(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetCustomAttributes(inherit: false).Any(a =>
                string.Equals(a.GetType().FullName, PublicCachedReadsAttributeFullName, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    // The most derived implementation of each hook is what a request runs; when it is declared anywhere
    // other than EntityControllerBase itself, a type in the controller's chain overrode it.
    private static bool OverridesReadScopeHook(Type type) =>
        type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(method => ReadScopeHookNames.Contains(method.Name, StringComparer.Ordinal))
            .Any(method => method.DeclaringType is { } declaring && !IsEntityControllerBase(declaring));

    private static bool IsEntityControllerBase(Type type) =>
        type.IsGenericType
        && string.Equals(type.GetGenericTypeDefinition().FullName, EntityControllerBaseFullName, StringComparison.Ordinal);
}
