using System.Collections;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>
    /// The framework's contract inspector, named by assembly-qualified string so the rule library keeps
    /// zero compile dependencies on the framework assemblies. A consumer's architecture test project
    /// references its Application assemblies, which reference MMCA.Common.Application, so it loads.
    /// </summary>
    private const string CqrsContractInspectorTypeName =
        "MMCA.Common.Application.UseCases.CqrsContractInspector, MMCA.Common.Application";

    /// <summary>The open command contract marker, matched by full name.</summary>
    private const string CommandContractMarkerFullName = "MMCA.Common.Application.UseCases.Contracts.ICommand`1";

    /// <summary>The open query contract marker, matched by full name.</summary>
    private const string QueryContractMarkerFullName = "MMCA.Common.Application.UseCases.Contracts.IQuery`1";

    /// <summary>
    /// Every request carrying a CQRS contract marker (<c>ICommand&lt;TResult&gt;</c> or
    /// <c>IQuery&lt;TResult&gt;</c>, including every <c>IInternalCommand</c>, which declares
    /// <c>ICommand&lt;Result&gt;</c>) is handled by a handler of the matching kind returning the
    /// declared result type. The internal-command dispatcher resolves
    /// <c>ICommandHandler&lt;TCommand, Result&gt;</c>, so a handler declared with any other result type
    /// is otherwise found only in production, as a missing handler.
    /// </summary>
    /// <remarks>
    /// The comparison is the framework's own <c>CqrsContractInspector.FindContractMismatches</c>, run
    /// over every assembly of the map; a request with no marker is not judged.
    /// </remarks>
    /// <param name="map">The repo's architecture map.</param>
    public static void CqrsContractsMatchHandlers(IArchitectureMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        var inspector = Type.GetType(CqrsContractInspectorTypeName, throwOnError: false)
            ?? throw new InvalidOperationException(
                "CqrsContractInspector could not be loaded: the architecture test project must reference MMCA.Common.Application (directly or through its Application assemblies).");

        var find = inspector.GetMethod("FindContractMismatches", [typeof(IEnumerable<Assembly>)])
            ?? throw new InvalidOperationException("CqrsContractInspector.FindContractMismatches(IEnumerable<Assembly>) was not found.");

        IEnumerable<Assembly> assemblies = [.. map.Layers.Select(layer => layer.Assembly).Distinct()];
        var mismatches = (IEnumerable?)find.Invoke(null, [assemblies]) ?? Array.Empty<object>();

        var violations = mismatches
            .Cast<object>()
            .Select(mismatch => $"  - {mismatch.GetType().GetMethod("Describe")?.Invoke(mismatch, null)}")
            .Order(StringComparer.Ordinal);

        ArchitectureAssert.NoViolations(violations,
            "a request's CQRS contract marker must agree with its handler: an IInternalCommand (ICommand<Result>) "
                + "needs an ICommandHandler<TCommand, Result>, or the dispatcher finds no handler at run time");
    }

    /// <summary>
    /// The number of distinct concrete requests across the map's assemblies that carry a CQRS contract
    /// marker (<c>ICommand&lt;TResult&gt;</c> or <c>IQuery&lt;TResult&gt;</c>, matched by full name),
    /// the population <see cref="CqrsContractsMatchHandlers"/> judges. Used by
    /// <see cref="CqrsContractTestsBase"/> as a non-vacuity guard.
    /// </summary>
    /// <param name="map">The repo's architecture map.</param>
    /// <returns>The count of distinct concrete marked request types.</returns>
    internal static int CqrsContractCount(IArchitectureMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        return map.Layers
            .Select(layer => layer.Assembly)
            .Distinct()
            .SelectMany(assembly => assembly.LoadableTypes)
            .Where(type => type is { IsAbstract: false, IsInterface: false, ContainsGenericParameters: false }
                && type.GetInterfaces().Any(IsCqrsContractMarker))
            .Distinct()
            .Count();
    }

    /// <summary>True for a closed <c>ICommand&lt;TResult&gt;</c> or <c>IQuery&lt;TResult&gt;</c> marker.</summary>
    private static bool IsCqrsContractMarker(Type contract) =>
        contract.IsGenericType
        && contract.GetGenericTypeDefinition().FullName is CommandContractMarkerFullName or QueryContractMarkerFullName;
}
