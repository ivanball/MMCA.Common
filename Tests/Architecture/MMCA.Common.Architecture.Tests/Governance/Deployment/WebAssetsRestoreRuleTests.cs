using MMCA.Common.Architecture.Tests.Governance.TestGaps;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Deployment;

/// <summary>
/// Fixture coverage for <see cref="ArchitectureRules.LockedBlazorProjectsStateWebAssets"/>: the rule
/// fires only for a Web or BlazorWebAssembly project that holds <c>.razor</c> files and commits a lock
/// file without stating the property. Each case builds a throwaway tree.
/// </summary>
public sealed class WebAssetsRestoreRuleTests
{
    private const string WebSdk = "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup /></Project>";
    private const string WasmSdk = "<Project Sdk=\"Microsoft.NET.Sdk.BlazorWebAssembly\"><PropertyGroup /></Project>";
    private const string RazorSdk = "<Project Sdk=\"Microsoft.NET.Sdk.Razor\"><PropertyGroup /></Project>";
    private const string WebSdkStated =
        "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><RequiresAspNetWebAssets>true</RequiresAspNetWebAssets></PropertyGroup></Project>";

    [Theory]
    [InlineData(WebSdk)]
    [InlineData(WasmSdk)]
    public void LockedRazorProject_WithoutProperty_Fails(string projectXml)
    {
        using var repo = new TempRepo();
        WriteProject(repo, "Source/App.UI.Web", projectXml, lockFile: true, razorFile: "Components/App.razor");

        var act = () => ArchitectureRules.LockedBlazorProjectsStateWebAssets(repo.Root);

        act.Should().Throw<Exception>().Which.Message.Should().Contain("Source/App.UI.Web/App.UI.Web.csproj");
    }

    [Fact]
    public void LockedRazorProject_StatingProperty_Passes()
    {
        using var repo = new TempRepo();
        WriteProject(repo, "Source/App.UI.Web", WebSdkStated, lockFile: true, razorFile: "Components/App.razor");

        var act = () => ArchitectureRules.LockedBlazorProjectsStateWebAssets(repo.Root);

        act.Should().NotThrow();
    }

    [Fact]
    public void RazorProject_WithoutLockFile_IsOutOfScope()
    {
        using var repo = new TempRepo();
        WriteProject(repo, "Source/App.UI.Web", WebSdk, lockFile: false, razorFile: "Components/App.razor");

        var act = () => ArchitectureRules.LockedBlazorProjectsStateWebAssets(repo.Root);

        act.Should().NotThrow();
    }

    [Fact]
    public void LockedWebProject_WithoutRazorFiles_IsOutOfScope()
    {
        using var repo = new TempRepo();
        WriteProject(repo, "Source/App.API", WebSdk, lockFile: true, razorFile: null);

        var act = () => ArchitectureRules.LockedBlazorProjectsStateWebAssets(repo.Root);

        act.Should().NotThrow();
    }

    [Fact]
    public void RazorOnlyUnderBuildOutput_IsOutOfScope()
    {
        using var repo = new TempRepo();
        WriteProject(repo, "Source/App.API", WebSdk, lockFile: true, razorFile: "obj/Debug/Generated.razor");

        var act = () => ArchitectureRules.LockedBlazorProjectsStateWebAssets(repo.Root);

        act.Should().NotThrow();
    }

    [Fact]
    public void LockedRazorClassLibrary_IsOutOfScope()
    {
        using var repo = new TempRepo();
        WriteProject(repo, "Source/App.UI", RazorSdk, lockFile: true, razorFile: "Pages/Home.razor");

        var act = () => ArchitectureRules.LockedBlazorProjectsStateWebAssets(repo.Root);

        act.Should().NotThrow();
    }

    private static void WriteProject(TempRepo repo, string folder, string projectXml, bool lockFile, string? razorFile)
    {
        var name = Path.GetFileName(folder);
        repo.Write($"{folder}/{name}.csproj", projectXml);
        if (lockFile)
        {
            repo.Write($"{folder}/packages.lock.json", "{ \"version\": 2, \"dependencies\": {} }");
        }

        if (razorFile is not null)
        {
            repo.Write($"{folder}/{razorFile}", "<h1>Hello</h1>");
        }
    }
}
