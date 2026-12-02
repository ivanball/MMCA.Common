using System.Globalization;
using MMCA.Common.Architecture.Tests.Governance.TestGaps;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Layout;

/// <summary>
/// Fixture coverage for <see cref="ArchitectureRules.FoldersStayNarrow"/>'s skip list: a
/// <c>Resources</c> folder is walked (its <c>.resx</c> files never count, hand-written code does), and
/// a <c>Platforms</c> tree is skipped only directly beneath a MAUI head. Each case builds a throwaway
/// tree one file over a cap of two.
/// </summary>
public sealed class FolderWidthRuleTests
{
    private const int Cap = 2;

    [Fact]
    public void CodeUnderResources_Counts()
    {
        using var repo = new TempRepo();
        WriteFiles(repo, "Source/App.API/Resources", ".cs");

        var act = () => ArchitectureRules.FoldersStayNarrow(repo.Root, Cap, []);

        act.Should().Throw<Exception>().Which.Message.Should().Contain("Source/App.API/Resources");
    }

    [Fact]
    public void ResxUnderResources_NeverCounts()
    {
        using var repo = new TempRepo();
        WriteFiles(repo, "Source/App.API/Resources", ".resx");

        var act = () => ArchitectureRules.FoldersStayNarrow(repo.Root, Cap, []);

        act.Should().NotThrow();
    }

    [Fact]
    public void PlatformsBeneathAMauiHead_IsSkipped()
    {
        using var repo = new TempRepo();
        repo.Write("Source/App.UI/App.UI.csproj", "<Project><PropertyGroup><UseMaui>true</UseMaui></PropertyGroup></Project>");
        WriteFiles(repo, "Source/App.UI/Platforms/Android", ".cs");

        var act = () => ArchitectureRules.FoldersStayNarrow(repo.Root, Cap, []);

        act.Should().NotThrow();
    }

    [Fact]
    public void PlatformsOutsideAMauiHead_Counts()
    {
        using var repo = new TempRepo();
        repo.Write("Source/App.Infrastructure/App.Infrastructure.csproj", "<Project><PropertyGroup /></Project>");
        WriteFiles(repo, "Source/App.Infrastructure/Platforms", ".cs");

        var act = () => ArchitectureRules.FoldersStayNarrow(repo.Root, Cap, []);

        act.Should().Throw<Exception>().Which.Message.Should().Contain("Source/App.Infrastructure/Platforms");
    }

    private static void WriteFiles(TempRepo repo, string folder, string extension)
    {
        for (var i = 0; i <= Cap; i++)
        {
            repo.Write(folder + "/File" + i.ToString(CultureInfo.InvariantCulture) + extension, "// fixture");
        }
    }
}
