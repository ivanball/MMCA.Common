using System.Globalization;
using MMCA.Common.Architecture.Tests.Governance.TestGaps;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Layout;

/// <summary>
/// Fixture coverage for how <see cref="ArchitectureRules.FoldersStayNarrow"/> counts partial files: a
/// <c>Type.Part.cs</c> with a <c>Type.cs</c> beside it is one unit with it, while a partial with no
/// <c>Type.cs</c> counts on its own.
/// </summary>
public sealed class FolderWidthPartialFilesTests
{
    private const string Folder = "Source/App.Domain/Things";

    private static void WriteSingles(TempRepo repo, int count)
    {
        for (var i = 0; i < count; i++)
        {
            repo.Write($"{Folder}/Single{i.ToString(CultureInfo.InvariantCulture)}.cs", "// fixture");
        }
    }

    [Fact]
    public void PartialsBesideTheirType_CountOnceWithIt()
    {
        using var repo = new TempRepo();
        WriteSingles(repo, 12);
        repo.Write($"{Folder}/Big.cs", "// fixture")
            .Write($"{Folder}/Big.Part1.cs", "// fixture")
            .Write($"{Folder}/Big.Part2.cs", "// fixture");

        var act = () => ArchitectureRules.FoldersStayNarrow(repo.Root, 13, []);

        act.Should().NotThrow();
    }

    [Fact]
    public void PartialsBesideTheirType_StillFail_WhenTheUnitsExceedTheCap()
    {
        using var repo = new TempRepo();
        WriteSingles(repo, 12);
        repo.Write($"{Folder}/Big.cs", "// fixture")
            .Write($"{Folder}/Big.Part1.cs", "// fixture");

        var act = () => ArchitectureRules.FoldersStayNarrow(repo.Root, 12, []);

        act.Should().Throw<Exception>()
            .Where(static e => e.Message.Contains(Folder + ": 13 direct code files", StringComparison.Ordinal));
    }

    [Fact]
    public void APartialWithNoTypeFileBesideIt_CountsOnItsOwn()
    {
        using var repo = new TempRepo();
        WriteSingles(repo, 12);
        repo.Write($"{Folder}/Orphan.Part.cs", "// fixture");

        var act = () => ArchitectureRules.FoldersStayNarrow(repo.Root, 12, []);

        act.Should().Throw<Exception>()
            .Where(static e => e.Message.Contains(Folder + ": 13 direct code files", StringComparison.Ordinal));
    }

    [Fact]
    public void APartialWithNoTypeFileBesideIt_Passes_WhenTheCapHasRoom()
    {
        using var repo = new TempRepo();
        WriteSingles(repo, 12);
        repo.Write($"{Folder}/Orphan.Part.cs", "// fixture");

        var act = () => ArchitectureRules.FoldersStayNarrow(repo.Root, 13, []);

        act.Should().NotThrow();
    }
}
