namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>The namespace of the framework's internal-command contract, matched by name (no reference on MMCA.Common.Application).</summary>
    private const string InternalCommandInterfaceNamespace = "MMCA.Common.Application.InternalCommands";

    /// <summary>The metadata name of <c>IInternalCommand</c>.</summary>
    private const string InternalCommandInterfaceName = "IInternalCommand";

    /// <summary>
    /// No internal command holds an entity on its persisted payload, directly or through a nested
    /// payload type, a collection or a nullable: an entity is any class implementing the framework's
    /// <c>IBaseEntity&lt;TId&gt;</c>, wherever it is declared. The internal-command twin of
    /// <see cref="IntegrationEventPayloadsHoldNoEntities"/>, walking the same way.
    /// </summary>
    /// <remarks>
    /// The internal-command serializer refuses a reference cycle with a <c>JsonException</c> inside the
    /// scheduling transaction, and an entity graph (a child pointing at its aggregate, an aggregate
    /// listing its children) is how a command payload acquires one. Even without a cycle an entity on
    /// the payload is a snapshot that is stale by the time the command runs: the command should carry
    /// the identifier and let its handler reload the aggregate. This rule moves that failure from the
    /// first schedule to the build.
    /// </remarks>
    /// <param name="map">The repo's architecture map.</param>
    public static void InternalCommandPayloadsHoldNoEntities(IArchitectureMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        var violations = new List<string>();

        foreach (var commandType in InternalCommands(map))
        {
            foreach (var (path, entityType) in EntitiesReachableFrom(commandType, commandType.Name, []))
            {
                violations.Add($"  - {commandType.FullName}: {path} is typed {entityType.Name}, an entity");
            }
        }

        ArchitectureAssert.NoViolations(violations,
            "internal commands must not carry entities: an entity graph puts reference cycles and a stale snapshot "
            + "into the persisted payload, and the internal-command serializer refuses a cycle at schedule time. "
            + "Carry the identifier and let the handler reload the aggregate");
    }

    /// <summary>
    /// Enumerates the concrete internal commands the map OWNS, scoped exactly as integration events are:
    /// module assemblies in a module-bearing (consumer) map, every layer in the framework's own map.
    /// </summary>
    private static IEnumerable<Type> InternalCommands(IArchitectureMap map)
    {
        var includeFrameworkLayers = map.ModuleNames.Count == 0;
        return map.Layers
            .Where(l => includeFrameworkLayers || l.Module.Length > 0)
            .Select(l => l.Assembly)
            .Distinct()
            .SelectMany(a => a.ConcreteClasses)
            .Where(IsInternalCommand);
    }

    private static bool IsInternalCommand(Type type) =>
        type.GetInterfaces().Any(i => string.Equals(i.Namespace, InternalCommandInterfaceNamespace, StringComparison.Ordinal)
            && string.Equals(i.Name, InternalCommandInterfaceName, StringComparison.Ordinal));
}
