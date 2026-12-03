using System.Diagnostics;
using System.Runtime.CompilerServices;
using MMCA.Common.AI.Observability;
using MMCA.Common.Aspire.Telemetry;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;

namespace MMCA.Common.Architecture.Tests.Governance.Telemetry;

/// <summary>
/// The trace half of <see cref="FrameworkMeterExportTests"/>: every activity source a Common package
/// creates is subscribed by the service defaults, because a source <c>AddServiceDefaults</c> does not
/// add records spans nobody exports, and nothing else notices. The sources are found at run time
/// across every <c>MMCA.Common.*</c> package this test project references: each static
/// <see cref="ActivitySource"/> field, read after its type initializer runs, and each
/// <c>ActivitySourceName</c> constant. Each name must appear in
/// <see cref="MMCA.Common.Aspire.Extensions.FrameworkActivitySourceNames"/>.
/// <para>
/// <see cref="OutboxPollFilterProcessor"/> keeps a second hand-copied list (the poll source and
/// operation names it suppresses, because the Aspire package references no Infrastructure); it is
/// pinned to the owners here as well, so a rename on either side fails this test instead of letting
/// idle polls flood the exporters.
/// </para>
/// </summary>
public sealed class FrameworkActivitySourceExportTests
{
    [Fact]
    public void EveryCommonActivitySource_IsExportedByTheServiceDefaults()
    {
        var published = PublishedActivitySourceNames();

        published.Should().NotBeEmpty("the scan must find the framework's own sources, or it checks nothing");
        published.Should().BeSubsetOf(
            MMCA.Common.Aspire.Extensions.FrameworkActivitySourceNames,
            "a Common activity source missing from the export list records spans nobody exports");
    }

    [Fact]
    public void TheExportList_NamesOnlySourcesCommonPublishes()
    {
        // The AI package's source is created by Microsoft.Extensions.AI under the name the package hands
        // to UseOpenTelemetry (AiUsageMeter.MeterName), so it has no ActivitySource field to find.
        var expected = PublishedActivitySourceNames();
        expected.Add(AiUsageMeter.MeterName);

        MMCA.Common.Aspire.Extensions.FrameworkActivitySourceNames.Should().BeSubsetOf(
            expected,
            "an export entry with no source behind it is a stale name");
    }

    [Fact]
    public void ThePollFilter_NamesTheSourcesAndOperationsTheProcessorsUse()
    {
        var infrastructure = typeof(OutboxProcessor).Assembly;
        var internalCommandMetrics = infrastructure.GetType(
            "MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing.InternalCommandMetrics",
            throwOnError: true)!;

        Constant(typeof(OutboxPollFilterProcessor), "OutboxActivitySourceName")
            .Should().Be(StaticActivitySourceName(typeof(OutboxProcessor), "OutboxActivitySource"));
        Constant(typeof(OutboxPollFilterProcessor), "PollActivityName")
            .Should().Be(Constant(typeof(OutboxProcessor), "PollActivityName"));
        Constant(typeof(OutboxPollFilterProcessor), "InternalCommandsActivitySourceName")
            .Should().Be(Constant(internalCommandMetrics, "MeterName"));
        Constant(typeof(OutboxPollFilterProcessor), "InternalCommandsPollActivityName")
            .Should().Be(Constant(typeof(InternalCommandProcessor), "PollActivityName"));
    }

    private static string Constant(Type type, string name)
    {
        var field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull("{0}.{1} is one end of a pinned pair; a rename must update this test", type.Name, name);
        return (string)field!.GetRawConstantValue()!;
    }

    private static string StaticActivitySourceName(Type type, string name)
    {
        var field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull("{0}.{1} is one end of a pinned pair; a rename must update this test", type.Name, name);
        RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        return ((ActivitySource)field!.GetValue(null)!).Name;
    }

    private static HashSet<string> PublishedActivitySourceNames()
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
                if (field.IsLiteral && field.FieldType == typeof(string) && field.Name == "ActivitySourceName")
                {
                    names.Add((string)field.GetRawConstantValue()!);
                }
                else if (!field.IsLiteral && field.FieldType == typeof(ActivitySource))
                {
                    RuntimeHelpers.RunClassConstructor(type.TypeHandle);
                    if (field.GetValue(null) is ActivitySource source)
                    {
                        names.Add(source.Name);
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
