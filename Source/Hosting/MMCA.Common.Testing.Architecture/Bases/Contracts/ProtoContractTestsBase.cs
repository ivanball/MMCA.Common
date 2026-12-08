namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Wire-contract guard for a repo's gRPC <c>.proto</c> files: the synchronous counterpart to
/// <see cref="IntegrationEventContractTestsBase"/>. Two checks: the frozen snapshot records every
/// contract line for review, and the published-contract check fails on a breaking change against
/// the <c>.proto</c> files at the base the change merges into.
/// </summary>
/// <remarks>
/// Consumer-facing, like <see cref="NamingConventionTestsBase"/>: MMCA.Common ships no <c>.proto</c>
/// of its own (it supplies the gRPC plumbing, not the contracts), so the framework does NOT subclass
/// this. A repo with a <c>*.Contracts</c> project does, listing every proto that project compiles.
/// <para>
/// To produce or refresh <see cref="FrozenProtoContracts"/>, print
/// <c>ArchitectureRules.BuildProtoContract(...)</c> for the same files and paste the result. The
/// snapshot is regenerated in the commit that changes the contract, so on its own it cannot tell an
/// addition from a removal; that is what
/// <see cref="ProtoContracts_ShouldNotBreak_ThePublishedContract"/> is for.
/// </para>
/// <para>
/// The published check reads git: in a pull-request job it compares against
/// <c>origin/&lt;base&gt;</c> and fails closed when that ref is missing (check out with
/// <c>fetch-depth: 0</c>); elsewhere it compares against <see cref="PublishedContractRef"/> and skips,
/// naming the reason, when the ref is not available (a shallow clone or a source archive).
/// </para>
/// </remarks>
public abstract class ProtoContractTestsBase
{
    /// <summary>The solution file marking the repo root, e.g. <c>MMCA.Store.slnx</c>.</summary>
    protected abstract string SolutionFileName { get; }

    /// <summary>
    /// The <c>.proto</c> files to pin, as repo-root-relative paths. Must name every <c>.proto</c>
    /// beneath a <c>*.Contracts</c> project's <c>Protos</c> folder (checked against the disk).
    /// </summary>
    protected abstract IReadOnlyList<string> ProtoFiles { get; }

    /// <summary>
    /// The committed snapshot: one line per service rpc, message field and enum value.
    /// </summary>
    protected abstract IReadOnlyList<string> FrozenProtoContracts { get; }

    /// <summary>
    /// The ref the published contract is read from outside a pull-request job. Default
    /// <c>origin/main</c>. <see cref="ArchitectureRules.PublishedContractRefVariable"/> overrides it.
    /// </summary>
    protected virtual string PublishedContractRef => "origin/main";

    /// <summary>
    /// Published contract lines whose removal is deliberate, each mapped to its written reason. Keep
    /// an entry after the removal ships: it is the record of the decision, and it lets the check
    /// pass on any branch cut before the removal reached the base.
    /// </summary>
    protected virtual IReadOnlyDictionary<string, string> AcceptedBreakingChanges { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    [Fact]
    public void ProtoContracts_ShouldMatch_TheFrozenSnapshot() =>
        ArchitectureRules.ProtoContractsMatchFrozenList(ProtoFiles, FrozenProtoContracts, SolutionFileName);

    /// <summary>
    /// Every <c>.proto</c> a <c>*.Contracts</c> project compiles is in <see cref="ProtoFiles"/>, so a
    /// newly added contract file cannot escape the frozen snapshot above.
    /// </summary>
    [Fact]
    public void ProtoFiles_ShouldList_EveryContractsProto() =>
        ArchitectureRules.ContractsProtosAreAllPinned(ArchitectureMapBase.FindRepoRoot(SolutionFileName), ProtoFiles);

    /// <summary>
    /// No rpc, field or enum value that the published contract carries is removed, renumbered,
    /// retyped or renamed, unless <see cref="AcceptedBreakingChanges"/> names it with a reason.
    /// </summary>
    [Fact]
    public void ProtoContracts_ShouldNotBreak_ThePublishedContract()
    {
        var repoRoot = ArchitectureMapBase.FindRepoRoot(SolutionFileName);
        var reference = ArchitectureRules.ResolvePublishedContractRef(PublishedContractRef);
        var published = ArchitectureRules.BuildPublishedProtoContract(repoRoot, ProtoFiles, reference);

        if (!published.IsAvailable)
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GITHUB_BASE_REF")))
            {
                ArchitectureAssert.NoViolations(
                    [$"  ! {published.UnavailableReason}"],
                    "a pull-request job must be able to read the published gRPC contract; check out "
                    + "with fetch-depth: 0 so origin/<base> and the merge base are present");
            }

            // xUnit v3 reports an exception whose message starts with this token as a dynamic skip.
            throw new InvalidOperationException(
                $"{Xunit.v3.DynamicSkipToken.Value}published gRPC contract not checked: {published.UnavailableReason}");
        }

        var current = ArchitectureRules.BuildProtoContract(ProtoFiles.Select(p => Path.Combine(repoRoot, p)));
        ArchitectureRules.AssertNoBreakingProtoChanges(published.Contract, current, AcceptedBreakingChanges);
    }
}
