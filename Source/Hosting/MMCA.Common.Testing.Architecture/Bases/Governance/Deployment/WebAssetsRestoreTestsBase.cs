namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Web-assets restore fitness function: a Blazor host or client project (Web or BlazorWebAssembly SDK)
/// with <c>.razor</c> files and a committed <c>packages.lock.json</c> states
/// <c>&lt;RequiresAspNetWebAssets&gt;true&lt;/RequiresAspNetWebAssets&gt;</c>, so a Docker restore from a
/// layer holding only project and lock files keeps the implicit
/// <c>Microsoft.AspNetCore.App.Internal.Assets</c> package and passes <c>--locked-mode</c>. Authored once
/// here and re-run as a thin subclass in each repo, which supplies its <see cref="RepoRoot"/>. See
/// <see cref="ArchitectureRules.LockedBlazorProjectsStateWebAssets(string)"/> for the scope.
/// </summary>
public abstract class WebAssetsRestoreTestsBase
{
    /// <summary>
    /// The repository root to walk, normally
    /// <c>ArchitectureMapBase.FindRepoRoot("&lt;Repo&gt;.slnx")</c>.
    /// </summary>
    protected abstract string RepoRoot { get; }

    [Fact]
    public void Locked_Blazor_projects_state_web_assets() =>
        ArchitectureRules.LockedBlazorProjectsStateWebAssets(RepoRoot);
}
