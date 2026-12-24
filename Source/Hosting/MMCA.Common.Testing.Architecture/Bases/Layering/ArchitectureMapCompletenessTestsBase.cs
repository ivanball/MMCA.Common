namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Map completeness fitness function: the architecture map is written by hand and most rules read only
/// the assemblies it names, so a module or a layer project missing from it is never checked and
/// nothing says so. This compares the map with the projects on disk
/// (<see cref="ArchitectureRules.ModuleProjectsAreMapped"/>).
/// </summary>
public abstract class ArchitectureMapCompletenessTestsBase
{
    /// <summary>The architecture map under test.</summary>
    protected abstract IArchitectureMap Map { get; }

    /// <summary>
    /// The absolute path of the repo root, usually <c>ArchitectureMapBase.FindRepoRoot("My.slnx")</c>.
    /// </summary>
    protected abstract string RepoRoot { get; }

    /// <summary>
    /// Module projects (by project name, no extension) reviewed as deliberately absent from the map, for
    /// example one whose platform assemblies the test process cannot load. Empty by default.
    /// </summary>
    protected virtual IReadOnlyCollection<string> ReviewedUnmappedProjects => [];

    [Fact]
    public void Module_projects_are_in_the_map() =>
        ArchitectureRules.ModuleProjectsAreMapped(Map, RepoRoot, ReviewedUnmappedProjects);
}
