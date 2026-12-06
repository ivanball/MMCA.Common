using MMCA.Common.Testing.UI.Theming;

namespace MMCA.Common.UI.Tests.Testing.Theming;

/// <summary>
/// The palette-token gate over MMCA.Common's own stylesheets (the shared layout, the components and
/// the hosts under <c>Source/</c>), the same subclass ADC and Store run over theirs.
/// </summary>
public sealed class MudPaletteVariableTests : MudPaletteVariableTestsBase
{
    protected override string RepoRoot => RepositoryRoot();

    protected override int MinimumStylesheets => 5;

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "MMCA.Common.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("MMCA.Common.slnx not found above the test output directory.");
    }
}
