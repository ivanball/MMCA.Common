namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Source-file length fitness function: no hand-written <c>.cs</c> file under <c>Source/</c> holds more
/// than <see cref="MaxLines"/> lines, except the files a repo's <see cref="BaselinePath"/> lists, each
/// at or under its recorded length. The baseline only shrinks (see
/// <see cref="ArchitectureRules.SourceFilesStayShort"/>). Authored once here and re-run as a thin
/// subclass in each repo, which supplies its <see cref="RepoRoot"/> and, while it still has offenders,
/// its baseline file.
/// </summary>
public abstract class SourceFileLengthTestsBase
{
    /// <summary>
    /// The repository root to walk, normally
    /// <c>ArchitectureMapBase.FindRepoRoot("&lt;Repo&gt;.slnx")</c>.
    /// </summary>
    protected abstract string RepoRoot { get; }

    /// <summary>The most lines a source file may hold.</summary>
    protected virtual int MaxLines => 400;

    /// <summary>
    /// The full path of the repo's baseline file (one <c>&lt;lines&gt; &lt;repo-relative path&gt;</c>
    /// entry per line), or <see langword="null"/> when no file is over the cap.
    /// </summary>
    protected virtual string? BaselinePath => null;

    [Fact]
    public void Source_files_stay_short() =>
        ArchitectureRules.SourceFilesStayShort(
            RepoRoot, MaxLines, ArchitectureRules.ReadSourceFileLengthBaseline(BaselinePath));
}
