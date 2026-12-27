using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Layering.ModuleReferences;

/// <summary>
/// Pins <see cref="ArchitectureRules.LayerEnforcementOptOutsMatchAllowlist"/> and its fact on
/// <see cref="CrossModuleReferenceTestsBase"/> against a throwaway repository in a temp folder.
/// </summary>
public sealed class LayerEnforcementOptOutRuleTests : IDisposable
{
    private const string Project = "MMCA.Fake.Alpha.Domain";
    private const string ProjectPath = "Source/Modules/Alpha/MMCA.Fake.Alpha.Domain/MMCA.Fake.Alpha.Domain.csproj";
    private const string OptOut = "<MmcaLayerEnforcement>false</MmcaLayerEnforcement>";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("xlayeroff-");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void NoOptOut_Passes()
    {
        WriteBuildFile(ProjectPath, string.Empty);

        Check().Should().NotThrow();
    }

    [Fact]
    public void UnlistedOptOut_IsReportedWithItsFile()
    {
        WriteBuildFile(ProjectPath, OptOut);

        Check().Should().Throw<Exception>()
            .Which.Message.Should().Contain($"undeclared layer-guard opt-out: {Project}").And.Contain(ProjectPath);
    }

    [Fact]
    public void ListedOptOutWithAReason_Passes()
    {
        WriteBuildFile(ProjectPath, OptOut);

        Check((Project, "generated code of a vendor")).Should().NotThrow();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void ListedOptOutWithoutAReason_IsReported(string reason)
    {
        WriteBuildFile(ProjectPath, OptOut);

        Check((Project, reason)).Should().Throw<Exception>().Which.Message.Should().Contain($"gives no reason: {Project}");
    }

    [Fact]
    public void ListedProjectThatNoLongerOptsOut_IsReported()
    {
        WriteBuildFile(ProjectPath, string.Empty);

        Check((Project, "generated code of a vendor")).Should().Throw<Exception>()
            .Which.Message.Should().Contain("stale or misspelled");
    }

    [Theory]
    [InlineData("Directory.Build.props")]
    [InlineData("Source/Directory.Build.targets")]
    public void OptOutInASharedFile_IsReportedEvenWhenTheProjectIsListed(string sharedFile)
    {
        WriteBuildFile(ProjectPath, OptOut);
        WriteBuildFile(sharedFile, OptOut);

        Check((Project, "generated code of a vendor")).Should().Throw<Exception>()
            .Which.Message.Should().Contain("shared file").And.Contain(sharedFile);
    }

    [Theory]
    [InlineData("<MmcaLayerEnforcement>False</MmcaLayerEnforcement>")]
    [InlineData("<MmcaLayerEnforcement>off</MmcaLayerEnforcement>")]
    [InlineData("<MmcaLayerEnforcement>$(SomethingElse)</MmcaLayerEnforcement>")]
    [InlineData("<mmcalayerenforcement>false</mmcalayerenforcement>")]
    [InlineData("<MmcaLayerEnforcement Condition=\"'$(CI)' == ''\">false</MmcaLayerEnforcement>")]
    public void EveryValueTheGuardDoesNotRunFor_CountsAsAnOptOut(string setting)
    {
        WriteBuildFile(ProjectPath, setting);

        Check().Should().Throw<Exception>().Which.Message.Should().Contain("undeclared layer-guard opt-out");
    }

    [Theory]
    [InlineData("<MmcaLayerEnforcement>true</MmcaLayerEnforcement>")]
    [InlineData("<MmcaLayerEnforcement> True </MmcaLayerEnforcement>")]
    [InlineData("<!-- <MmcaLayerEnforcement>false</MmcaLayerEnforcement> -->")]
    public void AGuardThatStaysOn_IsNotAnOptOut(string setting)
    {
        WriteBuildFile(ProjectPath, setting);

        Check().Should().NotThrow();
    }

    [Theory]
    [InlineData("Source/Modules/Alpha/obj/Copy.csproj")]
    [InlineData("Source/Modules/Alpha/bin/Copy.props")]
    [InlineData("node_modules/tool/Copy.targets")]
    public void BuildOutputAndPackages_AreIgnored(string path)
    {
        WriteBuildFile(ProjectPath, string.Empty);
        WriteBuildFile(path, OptOut);

        Check().Should().NotThrow();
    }

    [Fact]
    public void ANestedWorkTree_IsIgnored()
    {
        WriteBuildFile("worktrees/other/" + ProjectPath, OptOut);
        File.WriteAllText(Path.Combine(_root.FullName, "worktrees", "other", ".git"), "gitdir: elsewhere");

        Check().Should().NotThrow("another checkout is judged by its own run");
    }

    [Fact]
    public void AMalformedFileThatDoesNotNameTheProperty_IsIgnored()
    {
        File.WriteAllText(Path.Combine(_root.FullName, "template.props"), "<Project><#if></Project>");

        Check().Should().NotThrow();
    }

    [Fact]
    public void TestsBase_AllowsNoOptOutUnlessTheRepoOverridesTheList()
    {
        WriteBuildFile(ProjectPath, OptOut);

        var byDefault = new Probe(_root.FullName).LayerEnforcementOptOuts_ShouldMatch_TheAllowlist;
        byDefault.Should().Throw<Exception>().Which.Message.Should().Contain(Project);

        new ListingProbe(_root.FullName).LayerEnforcementOptOuts_ShouldMatch_TheAllowlist();
    }

    private Action Check(params (string Project, string Reason)[] allowed) =>
        () => ArchitectureRules.LayerEnforcementOptOutsMatchAllowlist(
            _root.FullName, allowed.ToDictionary(entry => entry.Project, entry => entry.Reason, StringComparer.Ordinal));

    private void WriteBuildFile(string relativePath, string property)
    {
        var path = Path.Combine(_root.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"<Project><PropertyGroup>{property}</PropertyGroup></Project>");
    }

    /// <summary>A consumer-shaped subclass, private so xUnit does not collect its inherited facts.</summary>
    private class Probe(string repoRoot) : CrossModuleReferenceTestsBase
    {
        // The opt-out rule reads files only and never asks for the map.
        protected override IArchitectureMap Map => null!;

        protected override string RepoRoot => repoRoot;

        protected override IReadOnlyCollection<string> AllowedCrossModuleReferences => [];
    }

    private sealed class ListingProbe(string repoRoot) : Probe(repoRoot)
    {
        protected override IReadOnlyDictionary<string, string> AllowedLayerEnforcementOptOuts { get; } =
            new Dictionary<string, string>(StringComparer.Ordinal) { [Project] = "generated code of a vendor" };
    }
}
