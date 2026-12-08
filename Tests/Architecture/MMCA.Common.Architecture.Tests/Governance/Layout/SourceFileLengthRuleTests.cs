using MMCA.Common.Architecture.Tests.Governance.TestGaps;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Layout;

/// <summary>
/// Self-tests for the source-file length rule: the violation and error
/// paths of <see cref="ArchitectureRules.SourceFilesStayShort"/> and
/// <see cref="ArchitectureRules.ReadSourceFileLengthBaseline"/>. Each case builds a throwaway repo
/// root with a <c>Source/</c> tree and a cap of ten lines.
/// </summary>
public sealed class SourceFileLengthRuleTests
{
    private const int Cap = 10;

    private static readonly IReadOnlyDictionary<string, int> EmptyBaseline = new Dictionary<string, int>();

    private static string Lines(int count) => string.Join("\n", Enumerable.Repeat("// line", count));

    private static Dictionary<string, int> Baseline(string path, int lines) => new() { [path] = lines };

    [Fact]
    public void Passes_WhenEveryFileIsWithinTheCapAndTheBaselineIsEmpty()
    {
        using var repo = new TempRepo()
            .Write("Source/A.cs", Lines(Cap))
            .Write("Source/Sub/B.cs", Lines(3));

        var act = () => ArchitectureRules.SourceFilesStayShort(repo.Root, Cap, EmptyBaseline);

        act.Should().NotThrow();
    }

    [Fact]
    public void Fails_NamingTheFile_WhenANewFileIsOverTheCapAndNotBaselined()
    {
        using var repo = new TempRepo()
            .Write("Source/Ok.cs", Lines(2))
            .Write("Source/Sub/Long.cs", Lines(Cap + 1));

        var act = () => ArchitectureRules.SourceFilesStayShort(repo.Root, Cap, EmptyBaseline);

        act.Should().Throw<Exception>()
            .Where(static e => e.Message.Contains("Source/Sub/Long.cs", StringComparison.Ordinal)
                && !e.Message.Contains("Source/Ok.cs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Cap + 5)]
    [InlineData(Cap + 3)]
    public void Passes_ForABaselinedFileAtOrUnderItsRecordedLengthButOverTheCap(int baselined)
    {
        using var repo = new TempRepo().Write("Source/Big.cs", Lines(Cap + 3));

        var act = () => ArchitectureRules.SourceFilesStayShort(repo.Root, Cap, Baseline("Source/Big.cs", baselined));

        act.Should().NotThrow();
    }

    [Fact]
    public void Fails_GrownPastItsBaseline_WhenABaselinedFileIsLongerThanItsNumber()
    {
        using var repo = new TempRepo().Write("Source/Big.cs", Lines(Cap + 6));

        var act = () => ArchitectureRules.SourceFilesStayShort(repo.Root, Cap, Baseline("Source/Big.cs", Cap + 2));

        act.Should().Throw<Exception>()
            .Where(static e => e.Message.Contains("Source/Big.cs", StringComparison.Ordinal)
                && e.Message.Contains("grown past its baseline", StringComparison.Ordinal));
    }

    [Fact]
    public void Fails_RemoveItsBaselineEntry_WhenABaselinedFileIsBackWithinTheCap()
    {
        using var repo = new TempRepo().Write("Source/Small.cs", Lines(Cap));

        var act = () => ArchitectureRules.SourceFilesStayShort(repo.Root, Cap, Baseline("Source/Small.cs", Cap + 4));

        act.Should().Throw<Exception>()
            .Where(static e => e.Message.Contains("Source/Small.cs", StringComparison.Ordinal)
                && e.Message.Contains("back within the cap; remove its baseline entry", StringComparison.Ordinal));
    }

    [Fact]
    public void Fails_NoLongerExists_WhenABaselinedPathHasNoFile()
    {
        using var repo = new TempRepo().Write("Source/Present.cs", Lines(2));

        var act = () => ArchitectureRules.SourceFilesStayShort(repo.Root, Cap, Baseline("Source/Gone.cs", Cap + 4));

        act.Should().Throw<Exception>()
            .Where(static e => e.Message.Contains("Source/Gone.cs", StringComparison.Ordinal)
                && e.Message.Contains("no longer exists", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Source/App/bin/Long.cs")]
    [InlineData("Source/App/obj/Long.cs")]
    [InlineData("Source/App/Migrations/Long.cs")]
    [InlineData("Source/App/Long.g.cs")]
    [InlineData("Source/App/Long.Designer.cs")]
    [InlineData("Source/App/Long.generated.cs")]
    public void Skips_BuildOutputMigrationsAndGeneratedFiles_EvenWhenLong(string path)
    {
        using var repo = new TempRepo()
            .Write("Source/App/Short.cs", Lines(2))
            .Write(path, Lines(Cap * 5));

        var act = () => ArchitectureRules.SourceFilesStayShort(repo.Root, Cap, EmptyBaseline);

        act.Should().NotThrow();
    }

    [Fact]
    public void Throws_WhenTheRootHasNoSourceFolder()
    {
        using var repo = new TempRepo().Write("Tests/A.cs", Lines(2));

        var act = () => ArchitectureRules.SourceFilesStayShort(repo.Root, Cap, EmptyBaseline);

        act.Should().Throw<InvalidOperationException>().WithMessage("*No Source/ tree*");
    }

    [Fact]
    public void Throws_WhenSourceHoldsNoCsFile()
    {
        using var repo = new TempRepo()
            .Write("Source/readme.txt", "text")
            .Write("Source/App/Long.g.cs", Lines(2));

        var act = () => ArchitectureRules.SourceFilesStayShort(repo.Root, Cap, EmptyBaseline);

        act.Should().Throw<InvalidOperationException>().WithMessage("*No source file*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void RejectsABlankRepoRoot(string? root)
    {
        var act = () => ArchitectureRules.SourceFilesStayShort(root!, Cap, EmptyBaseline);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RejectsAMaxLinesBelowOne(int maxLines)
    {
        var act = () => ArchitectureRules.SourceFilesStayShort("root", maxLines, EmptyBaseline);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void RejectsANullBaseline()
    {
        var act = () => ArchitectureRules.SourceFilesStayShort("root", Cap, null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void ReadBaseline_GivesAnEmptyMap_ForANullPath() =>
        ArchitectureRules.ReadSourceFileLengthBaseline(null).Should().BeEmpty();

    [Fact]
    public void ReadBaseline_IgnoresCommentsAndBlankLines_AndNormalizesBackslashes()
    {
        using var repo = new TempRepo().Write(
            "baseline.txt",
            "# a comment\n\n   \n  # indented comment\n412 Source\\Core\\Big.cs\n500 Source/Other.cs\n");

        var baseline = ArchitectureRules.ReadSourceFileLengthBaseline(Path.Combine(repo.Root, "baseline.txt"));

        baseline.Should().BeEquivalentTo(new Dictionary<string, int>
        {
            ["Source/Core/Big.cs"] = 412,
            ["Source/Other.cs"] = 500,
        });
    }

    [Theory]
    [InlineData("Source/NoNumber.cs")]
    [InlineData("abc Source/NotNumeric.cs")]
    [InlineData("0 Source/Zero.cs")]
    [InlineData("-5 Source/Negative.cs")]
    public void ReadBaseline_Throws_NamingTheLine_ForAMalformedEntry(string entry)
    {
        using var repo = new TempRepo().Write("baseline.txt", "# header\n" + entry + "\n");
        var path = Path.Combine(repo.Root, "baseline.txt");

        var act = () => ArchitectureRules.ReadSourceFileLengthBaseline(path);

        act.Should().Throw<InvalidOperationException>()
            .Where(e => e.Message.Contains(":2:", StringComparison.Ordinal)
                && e.Message.Contains(entry, StringComparison.Ordinal));
    }

    [Fact]
    public void ReadBaseline_Throws_NamingTheLine_ForADuplicatePath()
    {
        using var repo = new TempRepo().Write("baseline.txt", "400 Source/Dup.cs\n450 Source\\Dup.cs\n");
        var path = Path.Combine(repo.Root, "baseline.txt");

        var act = () => ArchitectureRules.ReadSourceFileLengthBaseline(path);

        act.Should().Throw<InvalidOperationException>()
            .Where(static e => e.Message.Contains(":2:", StringComparison.Ordinal)
                && e.Message.Contains("Source/Dup.cs", StringComparison.Ordinal)
                && e.Message.Contains("listed twice", StringComparison.Ordinal));
    }
}
