namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Fitness guard for the synchronous service call graph of a repo split into services: fails on a
/// call cycle among the typed gRPC clients the service hosts register, unless the cycle is allowed
/// with a written reason, and fails on an allowed cycle that no longer exists.
/// </summary>
/// <remarks>
/// Consumer-facing: MMCA.Common hosts no services of its own. A repo with more than one service
/// host subclasses this, naming each service's host project and the <c>*.Contracts</c> project that
/// owns its typed clients. The graph is read from source by
/// <see cref="ArchitectureRules.BuildServiceCallGraph"/>; see its remarks for the naming convention
/// it relies on.
/// </remarks>
public abstract class ServiceCallCycleTestsBase
{
    /// <summary>The solution file marking the repo root, e.g. <c>MMCA.ADC.slnx</c>.</summary>
    protected abstract string SolutionFileName { get; }

    /// <summary>Each service name mapped to its host project directory, relative to the repo root.</summary>
    protected abstract IReadOnlyDictionary<string, string> ServiceHostDirectories { get; }

    /// <summary>Each service name mapped to the <c>*.Contracts</c> project owning its typed clients.</summary>
    protected abstract IReadOnlyDictionary<string, string> ContractsDirectories { get; }

    /// <summary>
    /// Known call cycles in canonical form (<c>A -&gt; B -&gt; A</c>, starting at the ordinally smallest
    /// service), each mapped to the reason it is kept. Default: none.
    /// </summary>
    protected virtual IReadOnlyDictionary<string, string> AllowedCycles { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    [Fact]
    public void ServiceCallGraph_ShouldHave_NoUnapprovedCycles()
    {
        var graph = BuildGraph();
        ArchitectureRules.AssertNoUnapprovedServiceCallCycles(graph, AllowedCycles);
    }

    /// <summary>
    /// Every named host and contracts directory exists, so a moved or renamed project cannot silently
    /// drop its edges from the graph.
    /// </summary>
    [Fact]
    public void ServiceHostDirectories_ShouldAll_Exist()
    {
        var repoRoot = ArchitectureMapBase.FindRepoRoot(SolutionFileName);
        var missing = ServiceHostDirectories.Values
            .Concat(ContractsDirectories.Values)
            .Where(directory => !Directory.Exists(Path.Combine(repoRoot, directory)))
            .Order(StringComparer.Ordinal)
            .Select(static directory => $"  - {directory}");

        ArchitectureAssert.NoViolations(
            missing,
            "every service host and contracts directory named for the call-cycle scan must exist");
    }

    private IReadOnlyDictionary<string, IReadOnlyList<string>> BuildGraph() =>
        ArchitectureRules.BuildServiceCallGraph(
            ArchitectureMapBase.FindRepoRoot(SolutionFileName),
            ServiceHostDirectories,
            ContractsDirectories);
}
