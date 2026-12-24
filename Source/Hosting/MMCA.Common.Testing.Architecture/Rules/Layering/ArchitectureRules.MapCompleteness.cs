namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>The layers a module declares as projects. A service host is an entry point, not a layer to check.</summary>
    private static readonly string[] ModuleLayerSegments =
    [
        .. Enum.GetValues<Layer>()
            .Where(layer => layer != Layer.ServiceHost)
            .Select(ArchitectureMapBase.Segment),
    ];

    /// <summary>
    /// Every module project on disk is a layer of the map. Rules read assemblies from the map, so a
    /// project missing from it is checked by none of them. A project counts as a module project when it
    /// sits under <c>Source/Modules</c>, or when its name is
    /// <c>{RepoToken}.{Module}.{Layer}</c> for a layer a module declares (Shared, Domain, Application,
    /// Infrastructure, API, UI, Grpc or Contracts) anywhere under <c>Source</c>. A project is matched
    /// with the map by its file name, which is its assembly name.
    /// </summary>
    /// <param name="map">The architecture map.</param>
    /// <param name="repoRoot">The repo root, the folder that holds <c>Source</c>.</param>
    /// <param name="reviewedUnmappedProjects">
    /// Project names (no extension) reviewed as deliberately absent from the map. An entry that is mapped
    /// or no longer on disk fails too.
    /// </param>
    public static void ModuleProjectsAreMapped(
        IArchitectureMap map,
        string repoRoot,
        IReadOnlyCollection<string> reviewedUnmappedProjects)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentNullException.ThrowIfNull(reviewedUnmappedProjects);

        var mapped = map.Layers
            .Select(layer => layer.Assembly.GetName().Name)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var onDisk = ModuleProjectFiles(map.RepoToken, repoRoot)
            .ToLookup(file => Path.GetFileNameWithoutExtension(file), StringComparer.Ordinal);

        onDisk.Should().NotBeEmpty(
            "the repo at {0} must hold at least one module project; a wrong root or a moved folder would pass unread",
            repoRoot);

        var violations = onDisk
            .Where(project => !mapped.Contains(project.Key) && !reviewedUnmappedProjects.Contains(project.Key, StringComparer.Ordinal))
            .SelectMany(project => project)
            .Order(StringComparer.Ordinal)
            .Select(file => $"  - {file}: not in the architecture map, so no rule that reads the map checks it")
            .Concat(reviewedUnmappedProjects
                .Where(entry => mapped.Contains(entry) || !onDisk.Contains(entry))
                .Order(StringComparer.Ordinal)
                .Select(entry => $"  - {entry}: stale reviewed entry (the project is mapped, or no longer on disk)"));

        ArchitectureAssert.NoViolations(
            violations,
            "every module project on disk is a layer of the architecture map; declare it with Module(...) in the map");
    }

    /// <summary>The repo-relative paths of the module projects under <c>Source</c>, build output excluded.</summary>
    private static IEnumerable<string> ModuleProjectFiles(string repoToken, string repoRoot)
    {
        var source = Path.Combine(repoRoot, "Source");
        return Directory.Exists(source)
            ? Directory.EnumerateFiles(source, "*.csproj", SearchOption.AllDirectories)
                .Select(file => RepoRelativeFolder(repoRoot, file))
                .Where(file => !IsSkippedFolder(file))
                .Where(file => file.StartsWith("Source/Modules/", StringComparison.Ordinal)
                    || IsModuleLayerName(repoToken, Path.GetFileNameWithoutExtension(file)))
            : [];
    }

    /// <summary>Whether a project name reads <c>{RepoToken}.{Module}.{Layer}</c>, with a module between the two.</summary>
    private static bool IsModuleLayerName(string repoToken, string project) =>
        ModuleLayerSegments.Any(segment =>
            project.StartsWith(repoToken + ".", StringComparison.Ordinal)
            && project.EndsWith("." + segment, StringComparison.Ordinal)
            && project.Length > repoToken.Length + segment.Length + 2);
}
