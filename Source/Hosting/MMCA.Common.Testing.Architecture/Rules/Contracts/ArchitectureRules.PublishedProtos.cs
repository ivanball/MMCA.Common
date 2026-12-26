using System.Diagnostics;
using System.Text;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>
    /// Environment variable that overrides the git ref the published gRPC contract is read from
    /// (see <see cref="ResolvePublishedContractRef"/>).
    /// </summary>
    public const string PublishedContractRefVariable = "MMCA_PUBLISHED_CONTRACT_REF";

    /// <summary>
    /// The published-contract lines a current contract no longer carries: every rpc, field or enum
    /// value present at the published ref and absent now. A renumbered, retyped or renamed member
    /// shows here too, because its published line no longer matches.
    /// </summary>
    /// <param name="publishedContract">The contract lines at the published ref (<see cref="BuildProtoContract"/> output).</param>
    /// <param name="currentContract">The contract lines of the working tree.</param>
    /// <returns>The removed published lines, sorted ordinally.</returns>
    /// <remarks>
    /// Additions are never breaking: a new rpc, field number or enum value is invisible to a peer
    /// built against the published generation. The frozen snapshot
    /// (<see cref="ProtoContractsMatchFrozenList"/>) still records them for review.
    /// </remarks>
    public static IReadOnlyList<string> FindBreakingProtoChanges(
        IReadOnlyCollection<string> publishedContract,
        IReadOnlyCollection<string> currentContract)
    {
        ArgumentNullException.ThrowIfNull(publishedContract);
        ArgumentNullException.ThrowIfNull(currentContract);

        return [.. publishedContract.Except(currentContract, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Fails when the current gRPC contract breaks the published one, unless each broken line is
    /// accepted with a written reason.
    /// </summary>
    /// <param name="publishedContract">The contract lines at the published ref.</param>
    /// <param name="currentContract">The contract lines of the working tree.</param>
    /// <param name="acceptedBreakingChanges">
    /// Published lines whose removal is deliberate, each mapped to its reason (for example, every peer
    /// that called the rpc ships in the same deploy). A blank reason is itself a violation.
    /// </param>
    /// <remarks>
    /// Unlike the frozen snapshot, the published side cannot be regenerated in the change that breaks
    /// it: it is read from git at the base the change merges into, so a removal has to be named in
    /// <paramref name="acceptedBreakingChanges"/>, where review sees it.
    /// </remarks>
    public static void AssertNoBreakingProtoChanges(
        IReadOnlyCollection<string> publishedContract,
        IReadOnlyCollection<string> currentContract,
        IReadOnlyDictionary<string, string> acceptedBreakingChanges)
    {
        ArgumentNullException.ThrowIfNull(acceptedBreakingChanges);

        var blankReasons = acceptedBreakingChanges
            .Where(static entry => string.IsNullOrWhiteSpace(entry.Value))
            .Select(static entry => $"  ? accepted without a reason: {entry.Key}");

        var breaking = FindBreakingProtoChanges(publishedContract, currentContract)
            .Where(line => !acceptedBreakingChanges.ContainsKey(line))
            .Select(static line => $"  - published but no longer present: {line}");

        ArchitectureAssert.NoViolations(
            blankReasons.Concat(breaking).Order(StringComparer.Ordinal),
            "the gRPC contract breaks the PUBLISHED contract (the .proto files at the base this change "
            + "merges into). A peer built against that generation still calls the removed rpc or reads "
            + "the removed field. Restore the member (add a new field number instead of reusing one), or "
            + "accept the removal with a reason in AcceptedBreakingChanges");
    }

    /// <summary>
    /// The git ref to read the published contract from: <see cref="PublishedContractRefVariable"/>
    /// when set, else <c>origin/&lt;GITHUB_BASE_REF&gt;</c> inside a GitHub pull-request job, else
    /// <paramref name="defaultRef"/>.
    /// </summary>
    /// <param name="defaultRef">The ref used outside CI, typically <c>origin/main</c>.</param>
    /// <returns>The ref to resolve.</returns>
    public static string ResolvePublishedContractRef(string defaultRef)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultRef);

        var overridden = Environment.GetEnvironmentVariable(PublishedContractRefVariable);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            return overridden.Trim();
        }

        var baseRef = Environment.GetEnvironmentVariable("GITHUB_BASE_REF");
        return string.IsNullOrWhiteSpace(baseRef) ? defaultRef : $"origin/{baseRef.Trim()}";
    }

    /// <summary>
    /// Builds the contract the given <c>.proto</c> files had at the merge base of
    /// <paramref name="publishedRef"/> and <c>HEAD</c>, read through <c>git</c>. A <c>*.Contracts</c>
    /// project's <c>.proto</c> that existed there and is gone from the working tree counts too, named or
    /// not: deleting the file and its list entry together would otherwise hide the removal.
    /// </summary>
    /// <param name="repoRoot">The repository root (the git working tree).</param>
    /// <param name="protoRelativePaths">The pinned <c>.proto</c> files, relative to the repo root.</param>
    /// <param name="publishedRef">The ref the change merges into (see <see cref="ResolvePublishedContractRef"/>).</param>
    /// <returns>
    /// The published contract, or an unavailable result naming why (no git, the ref is not fetched, a
    /// shallow clone without the merge base). A file absent at the base contributes nothing: it is new.
    /// </returns>
    public static PublishedProtoContract BuildPublishedProtoContract(
        string repoRoot,
        IReadOnlyCollection<string> protoRelativePaths,
        string publishedRef)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentNullException.ThrowIfNull(protoRelativePaths);
        ArgumentException.ThrowIfNullOrWhiteSpace(publishedRef);

        var verified = RunGit(repoRoot, "rev-parse", "--verify", "--quiet", $"{publishedRef}^{{commit}}");
        if (verified.ExitCode != 0)
        {
            return PublishedProtoContract.Unavailable(
                publishedRef,
                $"the ref '{publishedRef}' does not resolve in this checkout ({verified.Detail()})");
        }

        var mergeBase = RunGit(repoRoot, "merge-base", publishedRef, "HEAD");
        if (mergeBase.ExitCode != 0 || string.IsNullOrWhiteSpace(mergeBase.Output))
        {
            return PublishedProtoContract.Unavailable(
                publishedRef,
                $"no merge base between '{publishedRef}' and HEAD ({mergeBase.Detail()}); a shallow clone needs fetch-depth: 0");
        }

        var commit = mergeBase.Output.Trim();
        var listed = RunGit(repoRoot, "ls-tree", "-r", "--name-only", commit, "--", "Source");
        if (listed.ExitCode != 0)
        {
            return PublishedProtoContract.Unavailable(
                publishedRef,
                $"git could not list the files at {commit} ({listed.Detail()})");
        }

        // A contract file deleted together with its list entry is named by nobody any more, so the base
        // is asked for it.
        var deleted = listed.Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(IsContractsProto)
            .Where(path => !File.Exists(Path.Combine(repoRoot, path)));

        var lines = new List<string>();
        foreach (var normalized in protoRelativePaths.Select(path => path.Replace('\\', '/')).Union(deleted, StringComparer.Ordinal))
        {
            var exists = RunGit(repoRoot, "cat-file", "-e", $"{commit}:{normalized}");
            if (exists.ExitCode != 0)
            {
                // Not at the base: a new contract file, so nothing in it can be a removal.
                continue;
            }

            var shown = RunGit(repoRoot, "show", $"{commit}:{normalized}");
            if (shown.ExitCode != 0)
            {
                return PublishedProtoContract.Unavailable(
                    publishedRef,
                    $"git could not read {normalized} at {commit} ({shown.Detail()})");
            }

            lines.AddRange(DescribeProtoFile(shown.Output.Split('\n')));
        }

        return new PublishedProtoContract(
            publishedRef,
            commit,
            [.. lines.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            UnavailableReason: null);
    }

    /// <summary>Runs one git command in the repository root and captures its output.</summary>
    private static GitResult RunGit(string repoRoot, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return new GitResult(-1, string.Empty, "git did not start");
            }

            // stderr drains on its own thread so neither pipe can fill and block git; every command
            // here is local (no network, no prompt), so reading stdout to the end is bounded.
            var error = new StringBuilder();
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (error)
                    {
                        error.AppendLine(e.Data);
                    }
                }
            };
            process.BeginErrorReadLine();

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();

            lock (error)
            {
                return new GitResult(process.ExitCode, output, error.ToString());
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new GitResult(-1, string.Empty, $"git is not available: {ex.Message}");
        }
    }

    /// <summary>One git invocation's result.</summary>
    private sealed record GitResult(int ExitCode, string Output, string Error)
    {
        public string Detail() =>
            $"exit {ExitCode}{(string.IsNullOrWhiteSpace(Error) ? string.Empty : $": {Error.Trim()}")}";
    }
}
