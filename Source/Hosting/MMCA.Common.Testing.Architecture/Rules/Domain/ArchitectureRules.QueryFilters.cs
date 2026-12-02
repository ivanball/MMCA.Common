using MMCA.Common.Testing.Architecture.Metadata;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>The EF Core type that declares both <c>IgnoreQueryFilters</c> overloads.</summary>
    private const string QueryableExtensionsTypeName = "Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions";

    /// <summary>The EF Core member that drops global query filters.</summary>
    private const string IgnoreQueryFiltersMemberName = "IgnoreQueryFilters";

    /// <summary>
    /// The framework registers two named global query filters, <c>SoftDelete</c> and <c>Tenant</c>,
    /// and EF's parameterless <c>IgnoreQueryFilters()</c> drops BOTH. A call that means "include the
    /// soft-deleted rows" therefore also reads every tenant's rows. This rule fails on any call to the
    /// parameterless overload; name the filter instead (<c>IgnoreQueryFilters(["SoftDelete"])</c>),
    /// which is what the repository's own <c>ignoreQueryFilters</c> flag does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>How it looks.</b> The IL of every assembly the map registers, read straight from its file
    /// (the same reader the hard-delete rule uses): a call to
    /// <c>EntityFrameworkQueryableExtensions.IgnoreQueryFilters</c> whose referenced signature takes the
    /// source alone is the parameterless overload; the named overload takes the filter keys as well and
    /// passes. Compiler-generated state machines and closures answer for the type that declares them.
    /// </para>
    /// <para>
    /// <b>Allowlist entries</b> are type full names or namespace prefixes, matched exactly like the
    /// hard-delete allowlist, for the rare type that genuinely must drop every filter (say so beside
    /// the entry). An empty list bans the parameterless call outright.
    /// </para>
    /// </remarks>
    /// <param name="map">The repo's architecture map.</param>
    /// <param name="allowedTypesAndNamespaces">
    /// Type full names or namespace prefixes where dropping every global filter is the deliberate,
    /// reviewed choice.
    /// </param>
    public static void NoParameterlessIgnoreQueryFilters(
        IArchitectureMap map,
        IReadOnlyCollection<string> allowedTypesAndNamespaces)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(allowedTypesAndNamespaces);

        var violations = new List<string>();

        foreach (var location in ScannableAssemblyLocations(map))
        {
            var module = MetadataModule.Load(location);

            foreach (var type in module.Types)
            {
                violations.AddRange(ParameterlessIgnoreQueryFiltersCallsIn(type, allowedTypesAndNamespaces));
            }
        }

        ArchitectureAssert.NoViolations(violations.Distinct(StringComparer.Ordinal),
            "EF's parameterless IgnoreQueryFilters() drops the Tenant filter along with SoftDelete, so a "
                + "query meant to include deleted rows reads every tenant's data. Name the filter: "
                + "IgnoreQueryFilters([\"SoftDelete\"])");
    }

    /// <summary>The parameterless <c>IgnoreQueryFilters</c> call sites inside one type's method bodies.</summary>
    private static IEnumerable<string> ParameterlessIgnoreQueryFiltersCallsIn(
        MetadataType type,
        IReadOnlyCollection<string> allowedTypesAndNamespaces)
    {
        if (IsAllowed(type.FullName, allowedTypesAndNamespaces))
        {
            yield break;
        }

        foreach (var method in type.Methods.Where(m => m.HasBody))
        {
            foreach (var instruction in method.Instructions)
            {
                if (instruction.Operand is MethodOperand callee && IsParameterlessIgnoreQueryFilters(callee))
                {
                    yield return $"  - {type.FullName}.{method.Name} calls IgnoreQueryFilters() with no filter name";
                }
            }
        }
    }

    /// <summary>True when the callee is EF Core's parameterless <c>IgnoreQueryFilters</c> overload.</summary>
    private static bool IsParameterlessIgnoreQueryFilters(MethodOperand callee) =>
        string.Equals(callee.Name, IgnoreQueryFiltersMemberName, StringComparison.Ordinal)
        && string.Equals(callee.DeclaringType?.FullName, QueryableExtensionsTypeName, StringComparison.Ordinal)
        && callee.ParameterTypes.Length == 1;
}
