using MMCA.Common.Testing.Architecture.Metadata;

namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Row-scope fitness function for hand-written code: a type that reads, or bulk-changes, an entity with
/// a declared <c>IEntityScopeProvider&lt;TEntity, TId&gt;</c> must go through that scope
/// (<c>EntityScope</c>), or be listed in <see cref="ReviewedUnscopedLoads"/> with the reason it may see
/// every row. The built-in update, delete and child-entity handlers apply the scope themselves; a
/// handler that loads the entity on its own repository serves, or changes, another caller's row to
/// whoever sends its id.
/// <para>
/// <b>What counts.</b> Any member of a repository contract closed over the entity that reads rows
/// (<c>IReadRepository</c> and the two interfaces it combines) and the two set-based writes of
/// <c>IWriteRepository</c>. Adding an entity, or stamping one already loaded, reads nothing. Every
/// concrete or static type of <see cref="TargetAssemblies"/> is judged, not only the handlers, so a load
/// moved to a helper is still seen; code the compiler nests in a type (an async body, a lambda) is
/// that type's code.
/// </para>
/// <para>
/// <b>What counts as going through the scope.</b> The type calls <c>EntityScope</c>, or uses the
/// entity's scope provider, for that entity. The rule judges the type and not each load in it, so a type
/// that scopes one load and not another passes. It does not see a load through a generic type parameter,
/// nor one through <c>IEntityQueryService</c>.
/// </para>
/// </summary>
public abstract class ScopedEntityLoadTestsBase
{
    private const string EntityScopeFullName = "MMCA.Common.Application.UseCases.Crud.Scoping.EntityScope";
    private const string PersistenceNamespace = "MMCA.Common.Application.Interfaces.Infrastructure.Persistence.";
    private const string WriteContract = PersistenceNamespace + "IWriteRepository`2";

    private static readonly string[] ReadContracts =
    [
        PersistenceNamespace + "IEntityReader`2",
        PersistenceNamespace + "IEntityQuerier`2",
        PersistenceNamespace + "IReadRepository`2",
    ];

    private static readonly string[] SetBasedWrites = ["ExecuteDeleteAsync", "ExecuteUpdateAsync"];

    /// <summary>The assemblies whose types are judged, usually the modules' Application assemblies.</summary>
    protected abstract IReadOnlyCollection<Assembly> TargetAssemblies { get; }

    /// <summary>
    /// The assemblies searched for scope providers. Defaults to <see cref="TargetAssemblies"/>.
    /// </summary>
    protected virtual IReadOnlyCollection<Assembly> ScopeProviderAssemblies => TargetAssemblies;

    /// <summary>
    /// The reviewed loads that run without the caller's scope, each as
    /// <c>{type full name}:{entity name}</c> with the reason it may (an internal command with no caller,
    /// a guest proved by a token). Empty by default.
    /// </summary>
    protected virtual IReadOnlyDictionary<string, string> ReviewedUnscopedLoads { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Minimum number of entities with a declared scope provider: a non-vacuity guard, so a renamed
    /// assembly cannot let the check pass without judging anything. Override to the repo's known count.
    /// </summary>
    protected virtual int MinimumScopedEntities => 1;

    [Fact]
    public void ScopedEntities_AreLoadedThroughTheirScope()
    {
        var offenders = UnscopedLoads()
            .Where(load => !ReviewedUnscopedLoads.ContainsKey(load))
            .ToList();

        offenders.Should().BeEmpty(
            "an entity with a scope provider belongs to its caller, and a hand-written load that skips the scope reads or changes another caller's row; load it through EntityScope, or list it in ReviewedUnscopedLoads with the reason it may see every row; unscoped: {0}",
            string.Join("; ", offenders));
    }

    [Fact]
    public void ReviewedUnscopedLoads_AreCurrentAndExplained()
    {
        var unscoped = UnscopedLoads().ToHashSet(StringComparer.Ordinal);

        var wrong = ReviewedUnscopedLoads
            .Where(entry => !unscoped.Contains(entry.Key) || string.IsNullOrWhiteSpace(entry.Value))
            .Select(entry => entry.Key)
            .Order(StringComparer.Ordinal)
            .ToList();

        wrong.Should().BeEmpty(
            "an entry that names no unscoped load (renamed, removed, or now scoped) hides a later change behind a review that already happened, and an entry without a reason was not reviewed; stale or unexplained: {0}",
            string.Join("; ", wrong));
    }

    [Fact]
    public void ScopedEntities_MeetTheFloor()
    {
        var count = ScopedEntities().Count;

        count.Should().BeGreaterThanOrEqualTo(
            MinimumScopedEntities,
            "the check judges loads of scoped entities, so it must find some (expected at least {0})",
            MinimumScopedEntities);
    }

    /// <summary>The unscoped loads found, as <c>{type full name}:{entity name}</c>, ordered.</summary>
    /// <returns>The identifiers checked against <see cref="ReviewedUnscopedLoads"/>.</returns>
    protected IEnumerable<string> UnscopedLoads()
    {
        var scoped = ScopedEntities().ToDictionary(entity => entity.FullName!.Replace('+', '/'), entity => entity.Name, StringComparer.Ordinal);

        return TargetAssemblies
            .Select(assembly => assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(location => MetadataModule.Load(location).Types)
            .Where(type => type is { DeclaringType: null, IsInterface: false })
            .SelectMany(type => UnscopedEntitiesIn(type, scoped).Select(entity => $"{type.ReflectionFullName}:{scoped[entity]}"))
            .Order(StringComparer.Ordinal);
    }

    /// <summary>The scoped entities a type (with everything nested in it) loads without ever asking for their scope.</summary>
    private static HashSet<string> UnscopedEntitiesIn(MetadataType type, Dictionary<string, string> scoped)
    {
        var loaded = new HashSet<string>(StringComparer.Ordinal);
        var throughScope = new HashSet<string>(StringComparer.Ordinal);

        foreach (var call in Calls(type))
        {
            var contract = call.DeclaringType.ElementType.FullName;
            if (string.Equals(contract, EntityScopeFullName, StringComparison.Ordinal))
                throughScope.UnionWith(call.GenericArguments.Select(argument => argument.FullName));
            else if (string.Equals(contract, DeclaredScopeProvider.ContractFullName, StringComparison.Ordinal))
                throughScope.Add(call.DeclaringType.Arguments[0].FullName);
            else if (ReachesRows(contract, call.Name))
                loaded.Add(call.DeclaringType.Arguments[0].FullName);
        }

        loaded.IntersectWith(scoped.Keys);
        loaded.ExceptWith(throughScope);
        return loaded;
    }

    /// <summary>Every member the type's own code, and the code nested in it at any depth, calls or takes a delegate to.</summary>
    private static IEnumerable<MethodOperand> Calls(MetadataType type) =>
        type.Methods
            .Where(method => method.HasBody)
            .SelectMany(method => method.Instructions)
            .Select(instruction => instruction.Operand)
            .OfType<MethodOperand>()
            .Concat(type.NestedTypes.SelectMany(Calls));

    private static bool ReachesRows(string contract, string member) =>
        ReadContracts.Contains(contract, StringComparer.Ordinal)
        || string.Equals(contract, WriteContract, StringComparison.Ordinal) && SetBasedWrites.Contains(member, StringComparer.Ordinal);

    private HashSet<Type> ScopedEntities() =>
        [.. DeclaredScopeProvider.In(ScopeProviderAssemblies).Select(declared => declared.Entity)];
}
