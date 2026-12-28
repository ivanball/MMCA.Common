using System.Runtime.Loader;

namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Keeps the framework-table flags of each migrations project's design-time factory in step with the host
/// settings they mirror. The flags are set by hand in the migrations project and the features are switched on
/// in the host's <c>appsettings</c>: when the two disagree, the next scaffolded migration adds or drops a
/// table the running model does not have, and nothing fails until a database is migrated.
/// <para>
/// The factory is the real one, loaded from the build output of the migrations project. A flag is read
/// through its effect, whether the model maps the table, and no database is opened. EF Core is reached by
/// reflection, so the package needs no reference to it; the derived test project has it through its own.
/// </para>
/// <para>
/// <b>Subclassing:</b> name every migrations project with the host that runs its model, and give the test
/// project a build-order-only reference to each
/// (<c>&lt;ProjectReference ... ReferenceOutputAssembly="false" /&gt;</c>), so the output read is never stale.
/// </para>
/// </summary>
public abstract class DesignTimeFactoryHostSettingsTestsBase
{
    private const string FactoryInterface = "Microsoft.EntityFrameworkCore.Design.IDesignTimeDbContextFactory`1";
    private const string ModelInterface = "Microsoft.EntityFrameworkCore.Metadata.IReadOnlyModel";

    /// <summary>The repository root, usually <see cref="ArchitectureMapBase.FindRepoRoot"/>.</summary>
    protected abstract string RepoRoot { get; }

    /// <summary>
    /// Each migrations project with the host whose settings it follows, both as folders below
    /// <see cref="RepoRoot"/>, for example <c>Source/Hosting/MyApp.Migrations.SqlServer.Sales</c> with
    /// <c>Source/Services/MyApp.Sales.Service</c>. The first folder is named as its assembly is.
    /// </summary>
    protected abstract IReadOnlyList<(string MigrationsProject, string Host)> MigrationsProjects { get; }

    /// <summary>
    /// The flags to compare: the change history and the recurring jobs. Override to add
    /// <see cref="DesignTimeFactoryFlag.Webhooks"/> or a flag of the app's own.
    /// </summary>
    protected virtual IReadOnlyList<DesignTimeFactoryFlag> Flags =>
        [DesignTimeFactoryFlag.AuditTrail, DesignTimeFactoryFlag.Scheduler];

    /// <summary>
    /// Every factory maps exactly the framework tables its host has, by the host's base settings and by
    /// those of each environment.
    /// </summary>
    [Fact]
    public void FactoryFlags_MatchTheHostSettings_InEveryEnvironment()
    {
        MigrationsProjects.Should().NotBeEmpty("at least one migrations project must be named, so that this fact checks something");

        ArchitectureAssert.NoViolations(
            MigrationsProjects.SelectMany(pair => Mismatches(pair.MigrationsProject, pair.Host)),
            "The scaffolded model must match the running one; correct whichever side is wrong");
    }

    /// <summary>
    /// Whether the model the design-time factory of <paramref name="migrationsProject"/> builds has the table
    /// of <paramref name="flag"/>, for a fact of the app's own about one table.
    /// </summary>
    /// <param name="migrationsProject">The folder of the migrations project below <see cref="RepoRoot"/>.</param>
    /// <param name="flag">The flag.</param>
    /// <returns><see langword="true"/> when the table is part of the next scaffolded migration.</returns>
    protected bool FactoryMaps(string migrationsProject, DesignTimeFactoryFlag flag)
    {
        ArgumentNullException.ThrowIfNull(flag);
        return ReadFactory(migrationsProject, [flag]).Mapped.Contains(flag);
    }

    private IEnumerable<string> Mismatches(string migrationsProject, string host)
    {
        var (database, mapped) = ReadFactory(migrationsProject, Flags);
        foreach (var (files, settings) in HostSettingsFiles.EveryEnvironment(Path.Combine(RepoRoot, host)))
        {
            foreach (var flag in Flags)
            {
                var enabled = settings.GetValueOrDefault($"{flag.Section}:Enabled") is { } value && bool.Parse(value);
                var home = settings.GetValueOrDefault($"{flag.Section}:DataSourceName") ?? "Default";
                var expected = enabled && (flag.InEveryDatabase || string.Equals(home, database, StringComparison.Ordinal));
                if (expected != mapped.Contains(flag))
                {
                    var place = flag.InEveryDatabase ? string.Empty : $" for the {home} database";
                    yield return $"{Path.GetFileName(migrationsProject)}: {flag.Name} is {!expected} on the design-time factory of the {database} database, "
                        + $"but {flag.Section}:Enabled is {enabled}{place} in {files} of {host}";
                }
            }
        }
    }

    private (string Database, HashSet<DesignTimeFactoryFlag> Mapped) ReadFactory(
        string migrationsProject,
        IReadOnlyList<DesignTimeFactoryFlag> flags)
    {
        var context = CreateContext(BuiltAssembly(migrationsProject));
        try
        {
            var model = ReadProperty(context, "Model");
            var findEntityType = model.GetType().GetInterface(ModelInterface)!.GetMethod("FindEntityType", [typeof(string)])!;
            return (
                (string)ReadProperty(ReadProperty(context, "DataSourceKey"), "Name"),
                [.. flags.Where(flag => findEntityType.Invoke(model, [flag.EntityType]) is not null)]);
        }
        finally
        {
            (context as IDisposable)?.Dispose();
        }
    }

    // The test runs from bin/<configuration>/<target framework>/, and the migrations project builds to the
    // same pair under its own folder.
    private string BuiltAssembly(string migrationsProject)
    {
        var testOutput = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var assembly = Path.GetFullPath(Path.Combine(
            RepoRoot, migrationsProject, "bin", testOutput.Parent!.Name, testOutput.Name, $"{Path.GetFileName(migrationsProject)}.dll"));

        File.Exists(assembly).Should().BeTrue(
            "{0} must be built before this test (give the test project a reference to it with ReferenceOutputAssembly=\"false\"), to {1}",
            migrationsProject,
            assembly);
        return assembly;
    }

    private static object CreateContext(string assemblyPath)
    {
        var (type, create) = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath).GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false })
            .Select(type => (Type: type, Create: type.GetInterface(FactoryInterface)?.GetMethod("CreateDbContext")))
            .Where(factory => factory.Create is not null)
            .Should().ContainSingle("{0} has one design-time factory", Path.GetFileName(assemblyPath))
            .Subject;

        return create!.Invoke(Activator.CreateInstance(type), BindingFlags.DoNotWrapExceptions, binder: null, [Array.Empty<string>()], culture: null)!;
    }

    private static object ReadProperty(object instance, string name) =>
        instance.GetType().GetProperty(name)?.GetValue(instance)
        ?? throw new InvalidOperationException($"{instance.GetType()} has no {name} to read; this fact needs a framework context.");
}
