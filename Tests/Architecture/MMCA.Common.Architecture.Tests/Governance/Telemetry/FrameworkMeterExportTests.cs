using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;

namespace MMCA.Common.Architecture.Tests.Governance.Telemetry;

/// <summary>
/// Every meter a Common package publishes is exported by the service defaults: a meter that
/// <c>AddServiceDefaults</c> does not subscribe records into nothing, and nothing else notices.
/// The meters are found at run time across every <c>MMCA.Common.*</c> package this test project
/// references (the packages that publish meters among them): each static <see cref="Meter"/> field,
/// read after its type initializer runs, and each <c>MeterName</c> constant (the name a meter
/// created through <see cref="IMeterFactory"/> carries). Each name must appear in
/// <see cref="MMCA.Common.Aspire.Extensions.FrameworkMeterNames"/>.
/// </summary>
public sealed class FrameworkMeterExportTests
{
    [Fact]
    public void EveryCommonMeter_IsExportedByTheServiceDefaults()
    {
        var published = PublishedMeterNames();

        published.Should().NotBeEmpty("the scan must find the framework's own meters, or it checks nothing");
        published.Should().BeSubsetOf(
            MMCA.Common.Aspire.Extensions.FrameworkMeterNames,
            "a Common meter missing from the export list is invisible in every host");
    }

    [Fact]
    public void TheExportList_NamesOnlyMetersCommonPublishes() =>
        MMCA.Common.Aspire.Extensions.FrameworkMeterNames.Should().BeSubsetOf(
            PublishedMeterNames(),
            "an export entry with no meter behind it is a stale name");

    private static HashSet<string> PublishedMeterNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var type in CommonAssemblies().SelectMany(LoadableTypes))
        {
            if (type.ContainsGenericParameters)
            {
                continue;
            }

            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (field.IsLiteral && field.FieldType == typeof(string) && field.Name == "MeterName")
                {
                    names.Add((string)field.GetRawConstantValue()!);
                }
                else if (!field.IsLiteral && field.FieldType == typeof(Meter))
                {
                    RuntimeHelpers.RunClassConstructor(type.TypeHandle);
                    if (field.GetValue(null) is Meter meter)
                    {
                        names.Add(meter.Name);
                    }
                }
            }
        }

        return names;
    }

    /// <summary>The Common packages next to this test assembly, test and fixture assemblies excluded.</summary>
    private static IEnumerable<Assembly> CommonAssemblies() =>
        Directory.EnumerateFiles(AppContext.BaseDirectory, "MMCA.Common.*.dll")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !name!.EndsWith(".Tests", StringComparison.Ordinal))
            .Select(name => Assembly.Load(new AssemblyName(name!)));

    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null)!;
        }
    }
}
