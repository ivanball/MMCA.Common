using System.Text.RegularExpressions;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>
    /// Builds the synchronous service call graph from source: an edge runs from a service to the
    /// owner of every typed gRPC client its host registers.
    /// </summary>
    /// <param name="repoRoot">The repository root.</param>
    /// <param name="serviceHostDirectories">
    /// Each service name mapped to its host project directory, relative to the repo root
    /// (for example <c>Engagement</c> to <c>Source/Services/MMCA.ADC.Engagement.Service</c>).
    /// </param>
    /// <param name="contractsDirectories">
    /// Each service name mapped to the <c>*.Contracts</c> project that owns its typed clients.
    /// </param>
    /// <returns>Each service mapped to the sorted, distinct services it calls (self-calls dropped).</returns>
    /// <remarks>
    /// A client registration is a method named <c>Add...Client</c> declared in a contracts project file
    /// that calls <c>AddTypedGrpcClient</c>; a call is any <c>.Add...Client(</c> invocation in a host
    /// project's <c>.cs</c> files (<c>bin</c> and <c>obj</c> excluded). A registration under another
    /// name is not seen, so keep the <c>Add...Client</c> convention for every typed client.
    /// </remarks>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> BuildServiceCallGraph(
        string repoRoot,
        IReadOnlyDictionary<string, string> serviceHostDirectories,
        IReadOnlyDictionary<string, string> contractsDirectories)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentNullException.ThrowIfNull(serviceHostDirectories);
        ArgumentNullException.ThrowIfNull(contractsDirectories);

        var registrationOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (owner, directory) in contractsDirectories)
        {
            foreach (var file in SourceFiles(Path.Combine(repoRoot, directory)))
            {
                var text = File.ReadAllText(file);
                if (!text.Contains("AddTypedGrpcClient", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (Match match in ClientRegistrationDeclaration.Matches(text))
                {
                    registrationOwners[match.Groups["name"].Value] = owner;
                }
            }
        }

        var graph = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (caller, directory) in serviceHostDirectories)
        {
            var callees = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var file in SourceFiles(Path.Combine(repoRoot, directory)))
            {
                foreach (Match match in ClientRegistrationCall.Matches(File.ReadAllText(file)))
                {
                    if (registrationOwners.TryGetValue(match.Groups["name"].Value, out var callee)
                        && !string.Equals(callee, caller, StringComparison.Ordinal))
                    {
                        callees.Add(callee);
                    }
                }
            }

            graph[caller] = [.. callees];
        }

        return graph;
    }

    /// <summary>
    /// Every elementary cycle in a call graph, each written once in a canonical rotation that starts
    /// at its ordinally smallest service: <c>A -&gt; B -&gt; C -&gt; A</c>.
    /// </summary>
    /// <param name="graph">Each service mapped to the services it calls.</param>
    /// <returns>The cycles, sorted ordinally.</returns>
    public static IReadOnlyList<string> FindServiceCallCycles(IReadOnlyDictionary<string, IReadOnlyList<string>> graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        var cycles = new SortedSet<string>(StringComparer.Ordinal);
        var nodes = graph.Keys
            .Concat(graph.Values.SelectMany(static callees => callees))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        // Each cycle is found from its smallest node only: the walk never enters a node that sorts
        // before the start, so every elementary cycle is reported exactly once.
        foreach (var start in nodes)
        {
            var path = new List<string> { start };
            WalkCycles(graph, start, start, path, cycles);
        }

        return [.. cycles];
    }

    /// <summary>
    /// Fails on a service call cycle that is not allowed with a reason, and on an allowed cycle that
    /// no longer exists (so the allow-list only ever shrinks with the code).
    /// </summary>
    /// <param name="graph">Each service mapped to the services it calls.</param>
    /// <param name="allowedCycles">Known cycles in canonical form, each mapped to its written reason.</param>
    public static void AssertNoUnapprovedServiceCallCycles(
        IReadOnlyDictionary<string, IReadOnlyList<string>> graph,
        IReadOnlyDictionary<string, string> allowedCycles)
    {
        ArgumentNullException.ThrowIfNull(allowedCycles);

        var cycles = FindServiceCallCycles(graph);

        var unapproved = cycles
            .Where(cycle => !allowedCycles.ContainsKey(cycle))
            .Select(static cycle => $"  + call cycle not on the allow-list: {cycle}");
        var stale = allowedCycles.Keys
            .Where(cycle => !cycles.Contains(cycle, StringComparer.Ordinal))
            .Select(static cycle => $"  - allowed cycle no longer present (remove the entry): {cycle}");
        var blank = allowedCycles
            .Where(static entry => string.IsNullOrWhiteSpace(entry.Value))
            .Select(static entry => $"  ? allowed without a reason: {entry.Key}");

        ArchitectureAssert.NoViolations(
            unapproved.Concat(stale).Concat(blank).Order(StringComparer.Ordinal),
            "the synchronous service call graph changed. A call cycle makes the services fail together "
            + "(a slow or down peer stalls its own callers) and forbids a reciprocal startup wait. Break "
            + "the cycle (an event, a cache, or moving the data), or allow it with a reason");
    }

    /// <summary>Depth-first walk that records every path returning to <paramref name="start"/>.</summary>
    private static void WalkCycles(
        IReadOnlyDictionary<string, IReadOnlyList<string>> graph,
        string start,
        string current,
        List<string> path,
        SortedSet<string> cycles)
    {
        if (!graph.TryGetValue(current, out var callees))
        {
            return;
        }

        foreach (var next in callees)
        {
            if (string.Equals(next, start, StringComparison.Ordinal))
            {
                if (path.Count > 1)
                {
                    cycles.Add(string.Join(" -> ", path.Append(start)));
                }

                continue;
            }

            if (string.CompareOrdinal(next, start) < 0 || path.Contains(next, StringComparer.Ordinal))
            {
                continue;
            }

            path.Add(next);
            WalkCycles(graph, start, next, path, cycles);
            path.RemoveAt(path.Count - 1);
        }
    }

    /// <summary>The <c>.cs</c> files beneath a project directory, build output excluded.</summary>
    private static IEnumerable<string> SourceFiles(string directory) =>
        Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
                .Where(static file => !file.Split(PathSeparators)
                    .Any(static segment => segment is "bin" or "obj"))
            : [];

    private static readonly char[] PathSeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    [GeneratedRegex(@"\bIServiceCollection\s+(?<name>Add\w+Client)\s*\(", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ClientRegistrationDeclaration { get; }

    [GeneratedRegex(@"\.(?<name>Add\w+Client)\s*\(", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ClientRegistrationCall { get; }
}
