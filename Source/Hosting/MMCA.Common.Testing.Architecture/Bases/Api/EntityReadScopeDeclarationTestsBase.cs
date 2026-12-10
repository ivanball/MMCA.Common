namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Read-scope declaration fitness function: every concrete controller built on
/// <c>EntityControllerBase</c> must say who may read its rows. The base reads (list, lookup, by-id,
/// cursor, change feed) and, since the write-scope check, the built-in update and delete all follow
/// <c>GetReadSpecificationAsync</c>, which by default scopes nothing; a controller that forgets the
/// override serves every row to every caller its authorization admits. A controller passes here when
/// it declares its scope in one of four ways:
/// <list type="bullet">
/// <item>it overrides <c>GetReadSpecificationAsync</c> or <c>GetExportSpecification</c> (the hook the
/// default read hook returns) anywhere below <c>EntityControllerBase</c> in its chain;</item>
/// <item>a concrete <c>IEntityScopeProvider&lt;TEntity, TId&gt;</c> for its entity is declared in
/// <see cref="ScopeProviderAssemblies"/>: the default read hook and the write handlers apply that
/// provider's scope, so the controller needs no override (registering the provider is the host's job,
/// which its registration tests cover);</item>
/// <item>it carries <c>[PublicCachedReads]</c>, on the type or inherited, which declares its rows public
/// (one shared cache for every caller);</item>
/// <item>it is a reviewed entry in <see cref="ReviewedUnscopedControllers"/>, by its type's
/// <c>FullName</c>: a controller whose every caller may read every row (an admin-only resource, a
/// reference table), reviewed once.</item>
/// </list>
/// <para>
/// Authored once here and adopted as a thin subclass per architecture test project: the subclass
/// supplies its <see cref="TargetAssemblies"/>, its reviewed entries and a
/// <see cref="MinimumScannedControllers"/> non-vacuity floor. <c>ControllerBase</c>,
/// <c>EntityControllerBase</c> and <c>PublicCachedReadsAttribute</c> are matched by full name, keeping
/// this package free of ASP.NET and API references (see the csproj note).
/// </para>
/// </summary>
public abstract class EntityReadScopeDeclarationTestsBase
{
    private const string ControllerBaseFullName = "Microsoft.AspNetCore.Mvc.ControllerBase";
    private const string PublicCachedReadsAttributeFullName = "MMCA.Common.API.Caching.PublicCachedReadsAttribute";
    private const string EntityControllerBaseFullName = "MMCA.Common.API.Controllers.EntityControllerBase`3";
    private const string EntityScopeProviderFullName = "MMCA.Common.Application.UseCases.Crud.Scoping.IEntityScopeProvider`2";

    /// <summary>The two hooks that set the read scope: the asynchronous one and the synchronous one it defaults to.</summary>
    private static readonly string[] ReadScopeHookNames = ["GetReadSpecificationAsync", "GetExportSpecification"];

    /// <summary>The assemblies whose controllers are scanned.</summary>
    protected abstract IReadOnlyCollection<Assembly> TargetAssemblies { get; }

    /// <summary>
    /// The assemblies searched for <c>IEntityScopeProvider&lt;TEntity, TId&gt;</c> implementations, usually
    /// the modules' Application assemblies. Defaults to <see cref="TargetAssemblies"/>.
    /// </summary>
    protected virtual IReadOnlyCollection<Assembly> ScopeProviderAssemblies => TargetAssemblies;

    /// <summary>
    /// Entity controllers reviewed as needing no read scope, each by its type's <c>FullName</c>: every
    /// caller the controller's authorization admits may read every row. Empty by default.
    /// </summary>
    protected virtual IReadOnlyCollection<string> ReviewedUnscopedControllers => [];

    /// <summary>
    /// Minimum number of concrete entity controllers the scan must discover: a non-vacuity guard, so a
    /// renamed assembly or a moved base cannot let the check pass without inspecting anything. Override
    /// to the repo's known count.
    /// </summary>
    protected virtual int MinimumScannedControllers => 1;

    /// <summary>
    /// Narrows the scan, for a target assembly that also holds controllers outside the rule (test
    /// doubles, a sample). Every concrete entity controller is scanned by default.
    /// </summary>
    /// <param name="controller">A concrete controller derived from <c>EntityControllerBase</c>.</param>
    /// <returns><see langword="true"/> to scan it.</returns>
    protected virtual bool IncludeController(Type controller) => true;

    [Fact]
    public void EntityControllers_DeclareTheirReadScope()
    {
        var offenders = UndeclaredControllers()
            .Where(controller => !ReviewedUnscopedControllers.Contains(controller, StringComparer.Ordinal))
            .ToList();

        offenders.Should().BeEmpty(
            "an entity controller's reads, update and delete follow GetReadSpecificationAsync, which scopes nothing by default, so a controller that never declares a scope serves every row to every caller its authorization admits; implement an IEntityScopeProvider for its entity, override GetReadSpecificationAsync (or GetExportSpecification), mark the controller [PublicCachedReads] when its rows are public, or list it in ReviewedUnscopedControllers once you have confirmed every admitted caller may read every row; undeclared: {0}",
            string.Join("; ", offenders));
    }

    [Fact]
    public void ReviewedUnscopedControllers_HaveNoStaleEntries()
    {
        var undeclared = UndeclaredControllers().ToHashSet(StringComparer.Ordinal);

        var stale = ReviewedUnscopedControllers
            .Where(entry => !undeclared.Contains(entry))
            .ToList();

        stale.Should().BeEmpty(
            "an entry that no longer names a scanned entity controller without a declared scope (renamed, removed, or now scoped) hides a later change behind a review that already happened; stale: {0}",
            string.Join("; ", stale));
    }

    [Fact]
    public void ScannedEntityControllers_MeetTheFloor()
    {
        var count = EntityControllers().Count();

        count.Should().BeGreaterThanOrEqualTo(
            MinimumScannedControllers,
            "the entity controller set must actually be inspected (expected at least {0})",
            MinimumScannedControllers);
    }

    /// <summary>The concrete controllers derived from <c>EntityControllerBase</c> that the scan includes.</summary>
    /// <returns>The scanned controller types.</returns>
    protected IEnumerable<Type> EntityControllers() =>
        TargetAssemblies
            .SelectMany(assembly => assembly.LoadableTypes)
            .Where(type => !type.IsAbstract && !type.IsGenericTypeDefinition && IsEntityController(type) && IncludeController(type));

    /// <summary>
    /// The <c>FullName</c> of every scanned controller that neither overrides a read-scope hook, nor has
    /// a scope provider for its entity, nor carries <c>[PublicCachedReads]</c>, ordered.
    /// </summary>
    /// <returns>The identifiers checked against <see cref="ReviewedUnscopedControllers"/>.</returns>
    protected IEnumerable<string> UndeclaredControllers()
    {
        var scopedEntities = ScopedEntities();

        return EntityControllers()
            .Where(type => !OverridesReadScopeHook(type)
                && !(EntityOf(type) is { } entity && scopedEntities.Contains(entity))
                && !CarriesPublicCachedReads(type))
            .Select(type => type.FullName!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
    }

    /// <summary>The entity types a concrete scope provider in <see cref="ScopeProviderAssemblies"/> scopes.</summary>
    private HashSet<Type> ScopedEntities() =>
    [
        .. ScopeProviderAssemblies
            .Distinct()
            .SelectMany(assembly => assembly.LoadableTypes)
            .Where(type => type is { IsAbstract: false, IsInterface: false, ContainsGenericParameters: false })
            .SelectMany(type => type.GetInterfaces())
            .Where(contract => contract.IsGenericType
                && string.Equals(contract.GetGenericTypeDefinition().FullName, EntityScopeProviderFullName, StringComparison.Ordinal))
            .Select(contract => contract.GetGenericArguments()[0]),
    ];

    /// <summary>The <c>TEntity</c> of the <c>EntityControllerBase</c> in the controller's chain.</summary>
    private static Type? EntityOf(Type controller)
    {
        for (var current = controller.BaseType; current is not null; current = current.BaseType)
        {
            if (IsEntityControllerBase(current))
            {
                return current.GetGenericArguments()[0];
            }
        }

        return null;
    }

    private static bool IsEntityController(Type type)
    {
        var derivesFromEntityControllerBase = false;
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (IsEntityControllerBase(current))
            {
                derivesFromEntityControllerBase = true;
            }

            if (string.Equals(current.FullName, ControllerBaseFullName, StringComparison.Ordinal))
            {
                return derivesFromEntityControllerBase;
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
