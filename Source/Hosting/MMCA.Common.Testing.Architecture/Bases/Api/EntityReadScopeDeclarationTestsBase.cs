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
/// default read hook returns) anywhere below <c>EntityControllerBase</c> in its chain, and the override
/// reads the caller: it uses a member of <see cref="CallerSources"/> (the current user, the tenant, a
/// scope provider, the controller's <c>User</c> or <c>HttpContext</c>). An override that reads nothing
/// about the caller (one that only orders the rows, or only wraps the base hook) gives every caller the
/// same rows, so the controller is judged as if it had no override;</item>
/// <item>a concrete <c>IEntityScopeProvider&lt;TEntity, TId&gt;</c> for its entity is declared in
/// <see cref="ScopeProviderAssemblies"/>: the default read hook and the write handlers apply that
/// provider's scope, so the controller needs no override. The provider must also be registered, because
/// an unregistered one scopes nothing: <see cref="RegisteredServiceTypes"/> says what is;</item>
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
/// <para>
/// <b>Where a caller read may sit.</b> The override is read from its compiled IL: its own body, every
/// method of the controller (or of its base types below <c>EntityControllerBase</c>) that it calls, at
/// any depth, the compiler-generated code of each (async state machines, lambda and closure classes,
/// local functions), and the member references of an expression tree the body builds (a member token
/// counts exactly like a call). A field of the controller whose declared type is a caller source (an
/// injected service, a captured primary-constructor parameter) counts when the walk reads it. A call to
/// the base hook, or to any other method of <c>EntityControllerBase</c>, is never followed.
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
    /// The service types the modules register, read from their real registration code:
    /// <c>[.. services.Select(descriptor =&gt; descriptor.ServiceType)]</c> after calling each module's
    /// <c>Add...</c> method on an empty <c>ServiceCollection</c>. Empty by default, which is right only
    /// while <see cref="ScopeProviderAssemblies"/> declares no scope provider: with one declared, the
    /// check fails until this is supplied.
    /// </summary>
    protected virtual IReadOnlyCollection<Type> RegisteredServiceTypes => [];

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
    /// Gets the caller sources: the full names of the types (a nested type as <c>Namespace.Outer+Inner</c>
    /// or <c>Namespace.Outer/Inner</c>, a generic type by its definition such as <c>Namespace.IFoo`2</c>),
    /// or <c>Type.Member</c> for a single member, whose use inside a read-scope override counts as reading
    /// the caller. Using a type counts through any of its members, a field declared as the type (or as a
    /// type that derives from it or implements it), a type token, or a type argument. Defaults to
    /// <c>ICurrentUserService</c>, <c>ITenantContext</c>, <c>IEntityScopeProvider`2</c>, the controller's
    /// <c>ControllerBase.User</c>, <c>ControllerBase.HttpContext</c> and <c>ControllerBase.Request</c>,
    /// <c>IHttpContextAccessor</c> and <c>ClaimsPrincipal</c>.
    /// </summary>
    /// <remarks>
    /// A consumer that reaches the caller through an accessor of its own overrides this and returns the
    /// defaults plus that type: <c>[.. base.CallerSources, "MyApp.Identity.ICallerContext"]</c>. When the
    /// gate reports a controller whose override does scope by the caller, but through such a type, add
    /// the type here; do not list the controller in <see cref="ReviewedUnscopedControllers"/>, which is
    /// for controllers that really serve every row to every admitted caller.
    /// </remarks>
    protected virtual IReadOnlyCollection<string> CallerSources =>
    [
        "MMCA.Common.Application.Interfaces.Infrastructure.Auth.ICurrentUserService",
        "MMCA.Common.Application.Interfaces.ITenantContext",
        EntityScopeProviderFullName,
        ControllerBaseFullName + ".User",
        ControllerBaseFullName + ".HttpContext",
        ControllerBaseFullName + ".Request",
        "Microsoft.AspNetCore.Http.IHttpContextAccessor",
        "System.Security.Claims.ClaimsPrincipal",
    ];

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
            "an entity controller's reads, update and delete follow GetReadSpecificationAsync, which scopes nothing by default, so a controller that never declares a scope serves every row to every caller its authorization admits, and an override counts only when it reads the caller (one that only orders the rows or only wraps the base hook gives every caller the same rows); implement an IEntityScopeProvider for its entity, make the GetReadSpecificationAsync (or GetExportSpecification) override read the caller (ICurrentUserService, ITenantContext, an IEntityScopeProvider, the controller's User or HttpContext; when it already does so through an accessor type of your own, add that type to CallerSources), mark the controller [PublicCachedReads] when its rows are public, or list it in ReviewedUnscopedControllers with a reason once you have confirmed every admitted caller may read every row; undeclared: {0}",
            string.Join("; ", offenders));
    }

    [Fact]
    public void DeclaredScopeProviders_AreRegistered()
    {
        var registered = RegisteredServiceTypes.ToHashSet();

        var unregistered = DeclaredScopeProviders()
            .Where(declared => !registered.Contains(declared.Contract))
            .Select(declared => declared.Provider.FullName!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        unregistered.Should().BeEmpty(
            "a scope provider scopes nothing until it is registered, and its entity's reads then serve every row; register it in its module, and return the service types the modules register from RegisteredServiceTypes; not registered: {0}",
            string.Join("; ", unregistered));
    }

    [Fact]
    public void ReviewedUnscopedControllers_HaveNoStaleEntries()
    {
        var undeclared = UndeclaredControllers().ToHashSet(StringComparer.Ordinal);

        var stale = ReviewedUnscopedControllers
            .Where(entry => !undeclared.Contains(entry))
            .ToList();

        stale.Should().BeEmpty(
            "an entry that no longer names a scanned entity controller without a declared scope (renamed, removed, or now scoped, including by an override that now reads the caller) hides a later change behind a review that already happened; stale: {0}",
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
    /// The <c>FullName</c> of every scanned controller that neither overrides a read-scope hook with an
    /// override that reads the caller, nor has a scope provider for its entity, nor carries
    /// <c>[PublicCachedReads]</c>, ordered.
    /// </summary>
    /// <returns>The identifiers checked against <see cref="ReviewedUnscopedControllers"/>.</returns>
    protected IEnumerable<string> UndeclaredControllers()
    {
        var scopedEntities = ScopedEntities();

        return EntityControllers()
            .Where(type => !OverridesReadScopeHookReadingTheCaller(type)
                && !(EntityOf(type) is { } entity && scopedEntities.Contains(entity))
                && !CarriesPublicCachedReads(type))
            .Select(type => type.FullName!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
    }

    /// <summary>The entity types a concrete scope provider in <see cref="ScopeProviderAssemblies"/> scopes.</summary>
    private HashSet<Type> ScopedEntities() =>
        [.. DeclaredScopeProviders().Select(declared => declared.Contract.GetGenericArguments()[0])];

    /// <summary>Every concrete scope provider in <see cref="ScopeProviderAssemblies"/>, once per scope contract it implements.</summary>
    private IEnumerable<(Type Provider, Type Contract)> DeclaredScopeProviders() =>
        ScopeProviderAssemblies
            .Distinct()
            .SelectMany(assembly => assembly.LoadableTypes)
            .Where(type => type is { IsAbstract: false, IsInterface: false, ContainsGenericParameters: false })
            .SelectMany(type => type.GetInterfaces(), (provider, contract) => (Provider: provider, Contract: contract))
            .Where(declared => declared.Contract.IsGenericType
                && string.Equals(declared.Contract.GetGenericTypeDefinition().FullName, EntityScopeProviderFullName, StringComparison.Ordinal));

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
    // other than EntityControllerBase itself, a type in the controller's chain overrode it. It declares a
    // scope only when it reads the caller (ReadScopeCallerScan).
    private bool OverridesReadScopeHookReadingTheCaller(Type type) =>
        type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(method => ReadScopeHookNames.Contains(method.Name, StringComparer.Ordinal))
            .Where(method => method.DeclaringType is { } declaring && !IsEntityControllerBase(declaring))
            .Any(method => ReadScopeCallerScan.ReadsTheCaller(method, OwnTypes(type), CallerSources));

    /// <summary>The controller and its base types below <c>EntityControllerBase</c>.</summary>
    private static List<Type> OwnTypes(Type controller)
    {
        var own = new List<Type>();
        for (var current = controller; current is not null && !IsEntityControllerBase(current); current = current.BaseType)
        {
            own.Add(current);
        }

        return own;
    }

    private static bool IsEntityControllerBase(Type type) =>
        type.IsGenericType
        && string.Equals(type.GetGenericTypeDefinition().FullName, EntityControllerBaseFullName, StringComparison.Ordinal);
}
