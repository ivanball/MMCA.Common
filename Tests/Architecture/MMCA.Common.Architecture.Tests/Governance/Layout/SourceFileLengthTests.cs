using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Layout;

/// <summary>
/// Source-file length rule, driven by the shared <see cref="SourceFileLengthTestsBase"/>: no hand-written
/// <c>.cs</c> file under this repo's <c>Source/</c> tree holds more than 400 lines, except the files in
/// <c>source-file-length-baseline.txt</c> (beside this file), each held at or under the length it had
/// when the rule was adopted. The baseline only shrinks: split a listed file and delete its entry.
/// </summary>
public sealed class SourceFileLengthTests : SourceFileLengthTestsBase
{
    private static readonly string Root = ArchitectureMapBase.FindRepoRoot("MMCA.Common.slnx");

    protected override string RepoRoot => Root;

    protected override string? BaselinePath => Path.Combine(
        Root, "Tests", "Architecture", "MMCA.Common.Architecture.Tests", "Governance", "Layout",
        "source-file-length-baseline.txt");
}
