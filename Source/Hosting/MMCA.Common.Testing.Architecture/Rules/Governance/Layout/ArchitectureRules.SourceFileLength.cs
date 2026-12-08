using System.Globalization;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>
    /// Source-file length fitness function: no hand-written <c>.cs</c> file under the repository's
    /// <c>Source/</c> tree runs past <paramref name="maxLines"/> lines, so a type that keeps growing is
    /// split (into partial files by concern, or into collaborators) before it becomes the one file
    /// nobody can review. It generalizes the code-behind cap of
    /// <see cref="UIArchitectureConventionTestsBase"/> from <c>*.razor.cs</c> to every source file.
    /// <para>
    /// <b>What is scanned.</b> Every <c>.cs</c> file under <c>Source/</c>, skipping the same build
    /// output and tool-owned trees as <see cref="FoldersStayNarrow"/> (<c>bin</c>, <c>obj</c>,
    /// <c>Migrations</c>, <c>node_modules</c>, <c>wwwroot</c>, <c>.git</c>) and generated files
    /// (<c>*.g.cs</c>, <c>*.generated.cs</c>, <c>*.Designer.cs</c>). Tests are not capped: a long test
    /// class is many independent facts.
    /// </para>
    /// <para>
    /// <b>The baseline only shrinks.</b> A file over the cap passes only when <paramref name="baseline"/>
    /// lists it, and only while it stays at or under its recorded length. A baselined file that no
    /// longer exists, or that is back within the cap, fails until its entry is removed, so the list can
    /// only get shorter. A new file over the cap always fails.
    /// </para>
    /// </summary>
    /// <param name="repoRoot">The repository root, typically from <see cref="ArchitectureMapBase.FindRepoRoot(string)"/>.</param>
    /// <param name="maxLines">The most lines a source file may hold.</param>
    /// <param name="baseline">
    /// Today's accepted offenders: repo-relative path (forward slashes) to the most lines the file may
    /// hold, typically from <see cref="ReadSourceFileLengthBaseline(string?)"/>.
    /// </param>
    /// <exception cref="InvalidOperationException">The repository has no <c>Source/</c> tree or no source file in it.</exception>
    public static void SourceFilesStayShort(string repoRoot, int maxLines, IReadOnlyDictionary<string, int> baseline)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLines, 1);
        ArgumentNullException.ThrowIfNull(baseline);

        var lengths = SourceFileLengths(repoRoot);
        var violations = new List<string>();

        foreach (var (path, lines) in lengths.Where(entry => entry.Value > maxLines))
        {
            if (!baseline.TryGetValue(path, out var allowed))
            {
                violations.Add($"  - {path}: {lines} lines (max {maxLines})");
            }
            else if (lines > allowed)
            {
                violations.Add($"  - {path}: {lines} lines, grown past its baseline of {allowed} (max {maxLines})");
            }
        }

        foreach (var (path, allowed) in baseline)
        {
            if (!lengths.TryGetValue(path, out var lines))
            {
                violations.Add($"  - {path}: baselined at {allowed} lines but no longer exists; remove its baseline entry");
            }
            else if (lines <= maxLines)
            {
                violations.Add($"  - {path}: {lines} lines, back within the cap; remove its baseline entry");
            }
        }

        violations.Sort(StringComparer.Ordinal);

        ArchitectureAssert.NoViolations(violations,
            $"a source file holds at most {maxLines} lines; split a long type into partial files by concern "
                + "(Type.Concern.cs beside Type.cs) or into collaborators, and never raise a baseline entry");
    }

    /// <summary>
    /// Reads a source-file length baseline: one <c>&lt;lines&gt; &lt;repo-relative path&gt;</c> entry per
    /// line, with blank lines and <c>#</c> comments ignored.
    /// </summary>
    /// <param name="baselinePath">The baseline file's full path, or <see langword="null"/> for an empty baseline.</param>
    /// <returns>Each baselined path (forward slashes) mapped to the most lines it may hold.</returns>
    /// <exception cref="FileNotFoundException">A path was given and no file exists there.</exception>
    /// <exception cref="InvalidOperationException">An entry is malformed or a path is listed twice.</exception>
    public static IReadOnlyDictionary<string, int> ReadSourceFileLengthBaseline(string? baselinePath)
    {
        var baseline = new Dictionary<string, int>(StringComparer.Ordinal);
        if (baselinePath is null)
        {
            return baseline;
        }

        var lineNumber = 0;
        foreach (var raw in File.ReadLines(baselinePath))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line is [] or ['#', ..])
            {
                continue;
            }

            var separator = line.IndexOf(' ', StringComparison.Ordinal);
            if (separator <= 0
                || !int.TryParse(line[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var lines)
                || lines < 1)
            {
                throw new InvalidOperationException(
                    $"{baselinePath}:{lineNumber}: expected '<lines> <repo-relative path>', found '{line}'");
            }

            var path = line[(separator + 1)..].Trim().Replace('\\', '/');
            if (!baseline.TryAdd(path, lines))
            {
                throw new InvalidOperationException($"{baselinePath}:{lineNumber}: '{path}' is listed twice");
            }
        }

        return baseline;
    }

    /// <summary>The line count of every hand-written source file, keyed by repo-relative path.</summary>
    private static Dictionary<string, int> SourceFileLengths(string repoRoot)
    {
        var source = Path.Combine(repoRoot, "Source");
        if (!Directory.Exists(source))
        {
            throw new InvalidOperationException($"No Source/ tree under '{repoRoot}': the length rule would pass vacuously.");
        }

        var lengths = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var folder = relative[..Math.Max(0, relative.AsSpan().LastIndexOf('/'))];
            if (IsSkippedFolder(folder) || IsGeneratedFile(Path.GetFileName(file)))
            {
                continue;
            }

            lengths[relative] = File.ReadAllLines(file).Length;
        }

        if (lengths.Count == 0)
        {
            throw new InvalidOperationException($"No source file under '{source}': the length rule would pass vacuously.");
        }

        return lengths;
    }
}
