namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    private const string LayerEnforcementProperty = "MmcaLayerEnforcement";

    /// <summary>
    /// Layer-guard fitness function: every project that switches the compile-time layer guard off
    /// (<c>MmcaLayerEnforcement</c>, errors <c>MMCA0001</c> and <c>MMCA0002</c>) must be listed with a
    /// reason, and every listed project must still do so. Without the guard some violations leave nothing
    /// for the other rules to find: a Domain project that references Entity Framework Core and does not
    /// use it yet compiles to an assembly that names no such reference.
    /// <para>
    /// <b>What is scanned.</b> Every project file, <c>.props</c> and <c>.targets</c> file under
    /// <paramref name="repoRoot"/>, except in <c>bin</c>, <c>obj</c>, <c>node_modules</c> and in another
    /// repository or work tree nested below it. The guard runs only for the value <see langword="true"/>, so any other value
    /// counts as switching it off, whatever condition the element carries.
    /// </para>
    /// <para>
    /// <b>A shared file is always a violation.</b> A setting in a <c>.props</c> or <c>.targets</c> file
    /// (typically <c>Directory.Build.props</c>) covers projects nobody named, so it cannot be listed.
    /// </para>
    /// <para>
    /// <b>What it cannot see.</b> A value that is in no such file: one passed on the command line
    /// (<c>-p:MmcaLayerEnforcement=false</c>) or set as an environment variable.
    /// </para>
    /// </summary>
    /// <param name="repoRoot">The repository root, typically from <see cref="ArchitectureMapBase.FindRepoRoot(string)"/>.</param>
    /// <param name="allowedOptOuts">The projects that may switch the guard off (project file name without extension), each with its reason.</param>
    public static void LayerEnforcementOptOutsMatchAllowlist(
        string repoRoot,
        IReadOnlyDictionary<string, string> allowedOptOuts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentNullException.ThrowIfNull(allowedOptOuts);

        const string reason =
            "a project may switch the layer guard off only with a reviewed entry and its reason in "
            + "AllowedLayerEnforcementOptOuts, and every entry must still be needed. Removing the forbidden "
            + "reference is the normal fix";

        var violations = new List<string>();
        var observed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var path in BuildFiles(new DirectoryInfo(repoRoot)).Where(SwitchesLayerGuardOff))
        {
            var relativePath = Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
            if (!IsProjectFile(path))
            {
                violations.Add($"  - layer guard switched off in a shared file, for projects nobody named: {relativePath}");
                continue;
            }

            var project = Path.GetFileNameWithoutExtension(path);
            observed.Add(project);
            if (!allowedOptOuts.ContainsKey(project))
            {
                violations.Add($"  - undeclared layer-guard opt-out: {project} (in {relativePath})");
            }
        }

        foreach (var (project, why) in allowedOptOuts.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            if (!observed.Contains(project))
            {
                violations.Add($"  - allowlist entry matches no opt-out (stale or misspelled): {project}");
            }
            else if (string.IsNullOrWhiteSpace(why))
            {
                violations.Add($"  - allowlist entry gives no reason: {project}");
            }
        }

        ArchitectureAssert.NoViolations(violations, reason);
    }

    /// <summary>The project, <c>.props</c> and <c>.targets</c> files of this repository, build output left out.</summary>
    private static IEnumerable<string> BuildFiles(DirectoryInfo directory)
    {
        foreach (var file in directory.EnumerateFiles())
        {
            if (IsProjectFile(file.Name)
                || file.Extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
                || file.Extension.Equals(".targets", StringComparison.OrdinalIgnoreCase))
            {
                yield return file.FullName;
            }
        }

        foreach (var child in directory.EnumerateDirectories())
        {
            if (child.Name is "bin" or "obj" or "node_modules" or ".git"
                || child.LinkTarget is not null
                || Path.Exists(Path.Combine(child.FullName, ".git")))
            {
                continue;
            }

            foreach (var file in BuildFiles(child))
            {
                yield return file;
            }
        }
    }

    /// <summary>Whether the file is a project file (<c>.csproj</c>, <c>.fsproj</c> and the like).</summary>
    private static bool IsProjectFile(string path) =>
        Path.GetExtension(path).EndsWith("proj", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the file sets the guard's property to anything but <see langword="true"/>, the only value the guard runs for.</summary>
    private static bool SwitchesLayerGuardOff(string path)
    {
        // The text check first: only a file that names the property has to be well-formed XML.
        var text = File.ReadAllText(path);
        return text.Contains(LayerEnforcementProperty, StringComparison.OrdinalIgnoreCase)
            && XDocument.Parse(text)
                .Descendants()
                .Any(static element =>
                    element.Name.LocalName.Equals(LayerEnforcementProperty, StringComparison.OrdinalIgnoreCase)
                    && !element.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
    }
}
