namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>Every concrete integration event declares an <c>int SchemaVersion</c> (ADR-010).</summary>
    public static void IntegrationEventsDeclareSchemaVersion(IArchitectureMap map)
    {
        var violations = IntegrationEvents(map)
            .Where(t => t.GetProperty("SchemaVersion", BindingFlags.Public | BindingFlags.Instance)?.PropertyType != typeof(int))
            .Select(t => $"  - {t.FullName} must declare an int SchemaVersion (supplied by BaseIntegrationEvent)");

        ArchitectureAssert.NoViolations(violations,
            "integration events must declare an int SchemaVersion so cross-service consumers have an explicit version signal (ADR-010)");
    }

    /// <summary>Every concrete integration event inherits <c>BaseIntegrationEvent</c> (the wire envelope).</summary>
    public static void IntegrationEventsInheritBaseIntegrationEvent(IArchitectureMap map)
    {
        var violations = IntegrationEvents(map)
            .Where(t => !t.HasBaseTypeStartingWith("MMCA.Common.Domain.DomainEvents.BaseIntegrationEvent"))
            .Select(t => $"  - {t.FullName} must inherit BaseIntegrationEvent (envelope + SchemaVersion)");

        ArchitectureAssert.NoViolations(violations,
            "integration events must inherit BaseIntegrationEvent so the cross-service envelope stays consistent");
    }

    /// <summary>
    /// Every concrete integration event carries <c>[EventName]</c>, so its outbox and inbox rows store a
    /// stable wire identity instead of a CLR type name that a rename, namespace move or assembly move
    /// would orphan. The attribute is matched by name and must be declared on the event itself
    /// (it is not inherited).
    /// </summary>
    public static void IntegrationEventsDeclareEventName(IArchitectureMap map)
    {
        var violations = IntegrationEvents(map)
            .Where(t => !t.GetCustomAttributesData().Any(a => string.Equals(a.AttributeType.FullName, EventNameAttributeFullName, StringComparison.Ordinal)))
            .Select(t => $"  - {t.FullName} must declare [EventName(\"<Module>.<Event>.v<N>\")]");

        ArchitectureAssert.NoViolations(violations,
            "integration events must carry [EventName] so persisted outbox and inbox rows survive a rename, namespace move or assembly move of the event type");
    }

    /// <summary>
    /// No two event types declare the same <c>[EventName]</c>. The outbox's reverse lookup resolves a
    /// stored name to the FIRST loaded type that declares it, so a duplicate silently routes every row
    /// of one event to the other type, and the frozen contract snapshot (keyed by the name) collapses
    /// the pair into one line instead of failing. Every class in every assembly of the map is
    /// scanned, framework layers included, domain events as well as integration events, because a
    /// collision with any type the host loads misroutes at runtime. Names compare ordinally, as the
    /// lookup does.
    /// </summary>
    /// <param name="map">The repo's architecture map.</param>
    public static void EventNamesAreUnique(IArchitectureMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        var violations = map.Layers
            .Select(l => l.Assembly)
            .Distinct()
            .SelectMany(a => a.ConcreteClasses)
            .Distinct()
            .Select(t => (Type: t, Name: DeclaredEventName(t)))
            .Where(e => e.Name is not null)
            .GroupBy(e => e.Name, StringComparer.Ordinal)
            .Where(g => g.Skip(1).Any())
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"  - [EventName(\"{g.Key}\")] is declared by "
                + string.Join(", ", g.Select(e => e.Type.FullName).Order(StringComparer.Ordinal)));

        ArchitectureAssert.NoViolations(violations,
            "every [EventName] must be unique: the outbox resolves a stored name to the first type that declares it, "
            + "so a duplicate routes one event's rows to the other type. Give each event its own versioned name");
    }

    /// <summary>
    /// No integration event holds an entity on its wire shape, directly or through a nested payload
    /// type, a collection or a nullable: an entity is any class implementing the framework's
    /// <c>IBaseEntity&lt;TId&gt;</c>, wherever it is declared.
    /// </summary>
    /// <remarks>
    /// The outbox serializer refuses a reference cycle with a <c>JsonException</c> rather than
    /// silently writing the back-reference as null, and an entity graph (a child pointing at its
    /// aggregate, an aggregate listing its children) is how an event contract acquires one. This
    /// rule moves that failure from the first runtime save to the build. It overlaps
    /// <see cref="IntegrationEventPayloadsAreDomainFree"/> on purpose: that rule judges by the
    /// declaring ASSEMBLY's name and stops at framework types, this one judges by the TYPE and walks
    /// every non-platform payload type, so an entity declared outside a <c>*.Domain</c> assembly, or
    /// reached through a framework type, is still caught.
    /// </remarks>
    /// <param name="map">The repo's architecture map.</param>
    public static void IntegrationEventPayloadsHoldNoEntities(IArchitectureMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        var violations = new List<string>();

        foreach (var eventType in IntegrationEvents(map))
        {
            foreach (var (path, entityType) in EntitiesReachableFrom(eventType, eventType.Name, []))
            {
                violations.Add($"  - {eventType.FullName}: {path} is typed {entityType.Name}, an entity");
            }
        }

        ArchitectureAssert.NoViolations(violations,
            "integration events must not carry entities: an entity graph puts reference cycles and the producer's "
            + "internal model on the wire, and the outbox serializer refuses a cycle at write time. "
            + "Project the values onto primitives or a contract record in Shared");
    }

    /// <summary>
    /// Walks a type's public instance properties, reporting every reachable entity type. Recurses
    /// into any payload type outside the platform (the BCL and Microsoft libraries are not walked),
    /// bounded by <paramref name="visited"/> so a self-referencing payload terminates.
    /// </summary>
    /// <param name="type">The type whose properties to walk.</param>
    /// <param name="path">The property path walked so far, used in the message.</param>
    /// <param name="visited">The types already walked on this branch.</param>
    /// <returns>One entry per reachable entity type, with the path that reaches it.</returns>
    private static IEnumerable<(string Path, Type EntityType)> EntitiesReachableFrom(
        Type type,
        string path,
        HashSet<Type> visited)
    {
        if (!visited.Add(type))
        {
            yield break;
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var propertyPath = $"{path}.{property.Name}";

            foreach (var candidate in UnwrapTypeArguments(property.PropertyType))
            {
                if (IsEntityType(candidate))
                {
                    yield return (propertyPath, candidate);
                    continue;
                }

                if (!IsWalkablePayloadType(candidate))
                {
                    continue;
                }

                foreach (var nested in EntitiesReachableFrom(candidate, propertyPath, visited))
                {
                    yield return nested;
                }
            }
        }
    }

    /// <summary>
    /// True for a class implementing <c>MMCA.Common.Domain.Interfaces.IBaseEntity&lt;TId&gt;</c>,
    /// matched by name because this package takes no reference on MMCA.Common.Domain.
    /// </summary>
    private static bool IsEntityType(Type type) =>
        type.IsClass
        && type.GetInterfaces().Any(i => string.Equals(i.Namespace, EntityInterfaceNamespace, StringComparison.Ordinal)
            && string.Equals(i.Name, EntityInterfaceName, StringComparison.Ordinal));

    /// <summary>
    /// True for a payload type worth walking: not a primitive, enum or string, and not declared by
    /// the platform (System or Microsoft assemblies), whose types hold no entities and would make the
    /// walk recurse through the whole runtime.
    /// </summary>
    private static bool IsWalkablePayloadType(Type type)
    {
        if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type.IsGenericParameter)
        {
            return false;
        }

        var assemblyName = type.Assembly.GetName().Name ?? string.Empty;
        return !assemblyName.StartsWith("System", StringComparison.Ordinal)
            && !assemblyName.StartsWith("Microsoft", StringComparison.Ordinal)
            && !string.Equals(assemblyName, "mscorlib", StringComparison.Ordinal)
            && !string.Equals(assemblyName, "netstandard", StringComparison.Ordinal);
    }

    /// <summary>Integration events live in a <c>*.IntegrationEvents</c> namespace within the Shared layer.</summary>
    public static void IntegrationEventsResideInSharedIntegrationEventsNamespace(IArchitectureMap map)
    {
        var sharedAssemblies = map.OfLayer(Layer.Shared).ToHashSet();
        var enforceSharedLayer = map.ModuleNames.Count > 0;
        var violations = IntegrationEvents(map)
            .Where(t => !IsInIntegrationEventsNamespace(t) || enforceSharedLayer && !sharedAssemblies.Contains(t.Assembly))
            .Select(t => $"  - {t.FullName} must live in a *.IntegrationEvents namespace in the Shared layer");

        ArchitectureAssert.NoViolations(violations,
            "integration events are cross-module contracts — they belong in the Shared layer's *.IntegrationEvents namespace");
    }

    /// <summary>
    /// Builds the frozen wire-contract snapshot: one line per integration event, keyed by its
    /// <c>[EventName]</c> wire identity when it declares one and by its full type name otherwise,
    /// listing its public instance properties below the framework envelope (an intermediate
    /// consumer base is included; <c>DateOccurred</c>, <c>MessageId</c> and <c>SchemaVersion</c> are
    /// not) sorted by name, with generic arguments spelled out (<c>Nullable&lt;Int32&gt;</c>) and a
    /// nullable reference annotation marked (<c>String?</c>, <c>IReadOnlyList&lt;String?&gt;</c>),
    /// lines sorted by key. Consumed by the per-repo IntegrationEventContractTestsBase, which
    /// compares it to a committed <c>ExpectedContract</c>.
    /// </summary>
    public static List<string> BuildIntegrationEventContract(IArchitectureMap map)
    {
        // NullabilityInfoContext caches per instance and is not thread-safe: one per build.
        var nullability = new NullabilityInfoContext();
        return [.. IntegrationEvents(map)
            .Select(t => DescribeIntegrationEvent(t, nullability))
            .Order(StringComparer.Ordinal)];
    }

    private const string FrameworkEnvelopeNamespace = "MMCA.Common.Domain.DomainEvents";

    /// <summary>Matched by name: this package takes no reference on MMCA.Common.Domain.</summary>
    private const string EventNameAttributeFullName = "MMCA.Common.Domain.Attributes.EventNameAttribute";

    /// <summary>The namespace of the framework's entity contract, matched by name for the same reason.</summary>
    private const string EntityInterfaceNamespace = "MMCA.Common.Domain.Interfaces";

    /// <summary>The metadata name of <c>IBaseEntity&lt;TId&gt;</c>, the interface every entity implements.</summary>
    private const string EntityInterfaceName = "IBaseEntity`1";

    private static string DescribeIntegrationEvent(Type eventType, NullabilityInfoContext nullability)
    {
        var properties = eventType
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => !string.Equals(p.DeclaringType?.Namespace, FrameworkEnvelopeNamespace, StringComparison.Ordinal))
            .GroupBy(p => p.Name, StringComparer.Ordinal)
            .Select(g => g.MaxBy(p => InheritanceDepth(p.DeclaringType))!)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => $"{p.Name}:{ContractTypeName(p.PropertyType, nullability.Create(p))}");

        return $"{ContractKey(eventType)} {{ {string.Join(", ", properties)} }}";
    }

    /// <summary>
    /// The event's wire identity: the <c>[EventName]</c> value the outbox and inbox store when the
    /// event declares one (so a CLR rename or namespace move does not churn the snapshot, exactly as
    /// it does not churn the wire), otherwise the full type name the outbox falls back to.
    /// </summary>
    private static string ContractKey(Type eventType) => DeclaredEventName(eventType) ?? eventType.FullName!;

    /// <summary>
    /// The <c>[EventName]</c> value a type declares on itself (the attribute is not inherited), read
    /// from metadata because this package takes no reference on MMCA.Common.Domain.
    /// </summary>
    /// <param name="type">The type to inspect.</param>
    /// <returns>The declared name, or <see langword="null"/> when the type declares none.</returns>
    private static string? DeclaredEventName(Type type)
    {
        var declared = type.GetCustomAttributesData()
            .FirstOrDefault(a => string.Equals(a.AttributeType.FullName, EventNameAttributeFullName, StringComparison.Ordinal));
        return declared?.ConstructorArguments.Count == 1 && declared.ConstructorArguments[0].Value is string name
            ? name
            : null;
    }

    /// <summary>
    /// The wire-shape name of a property type: the simple name, with generic arguments spelled out
    /// recursively, arrays suffixed and a nullable reference annotation marked with <c>?</c>, so a
    /// retyped generic argument or a member that may now be null changes the line. A nullable value
    /// type keeps its <c>Nullable&lt;T&gt;</c> spelling. Namespaces stay out because the wire carries
    /// none.
    /// </summary>
    private static string ContractTypeName(Type type, NullabilityInfo? info)
    {
        var marker = !type.IsValueType && info?.ReadState == NullabilityState.Nullable ? "?" : string.Empty;

        if (type.IsArray)
        {
            return ContractTypeName(type.GetElementType()!, info?.ElementType) + "[]" + marker;
        }

        if (!type.IsGenericType)
        {
            return type.Name + marker;
        }

        var tick = type.Name.IndexOf('`', StringComparison.Ordinal);
        var name = tick < 0 ? type.Name : type.Name[..tick];
        var arguments = type.GetGenericArguments()
            .Select((argument, i) => ContractTypeName(argument, info is not null && i < info.GenericTypeArguments.Length ? info.GenericTypeArguments[i] : null));
        return $"{name}<{string.Join(", ", arguments)}>{marker}";
    }

    /// <summary>How far below <see cref="object"/> a type sits; the most-derived re-declaration wins.</summary>
    private static int InheritanceDepth(Type? type)
    {
        var depth = 0;
        for (var current = type; current is not null; current = current.BaseType)
        {
            depth++;
        }

        return depth;
    }

    /// <summary>
    /// Enumerates the integration events the map OWNS. In a module-bearing (consumer) map only
    /// module assemblies are scanned: events shipped by the framework itself (for example
    /// <c>OutputCacheEvictionRequested</c>) are the framework's contract, gated by the framework's
    /// own conventions and public API baseline, so consumer residency rules and frozen snapshots
    /// neither police nor churn on them. The framework's own map has no modules and therefore
    /// scans every layer, keeping those same events covered at their source.
    /// </summary>
    private static IEnumerable<Type> IntegrationEvents(IArchitectureMap map)
    {
        var includeFrameworkLayers = map.ModuleNames.Count == 0;
        return map.Layers
            .Where(l => includeFrameworkLayers || l.Module.Length > 0)
            .Select(l => l.Assembly)
            .Distinct()
            .SelectMany(a => a.ConcreteClasses)
            .Where(IsIntegrationEvent);
    }

    private static bool IsIntegrationEvent(Type type) =>
        type.GetInterfaces().Any(i => string.Equals(i.Name, "IIntegrationEvent", StringComparison.Ordinal));

    private static bool IsInIntegrationEventsNamespace(Type type) =>
        type.Namespace?.Contains(".IntegrationEvents", StringComparison.Ordinal) == true;
}
