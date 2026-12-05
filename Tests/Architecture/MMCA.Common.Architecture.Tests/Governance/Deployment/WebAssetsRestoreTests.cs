using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Deployment;

/// <summary>
/// Web-assets restore rule, driven by the shared <see cref="WebAssetsRestoreTestsBase"/>: this repo's
/// locked Blazor projects (today the UI gallery) state <c>RequiresAspNetWebAssets</c>.
/// </summary>
public sealed class WebAssetsRestoreTests : WebAssetsRestoreTestsBase
{
    protected override string RepoRoot { get; } = ArchitectureMapBase.FindRepoRoot("MMCA.Common.slnx");
}
