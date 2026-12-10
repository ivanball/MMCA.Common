namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Request authorization fitness function (STRIDE-E-001): every concrete command and query says who may
/// run it. The authorization decorators deny only requests that implement <c>IRequiresPermission</c>;
/// anything else runs for any caller the hop admits. An HTTP endpoint adds <c>[HasPermission]</c> and the
/// fallback policy, but a gRPC service, an integration event handler, the outbox and an internal command
/// rely on the marker alone. A request passes here when it declares its authorization one way:
/// <list type="bullet">
/// <item>it implements <c>IRequiresPermission</c>;</item>
/// <item>it carries <c>[AuthorizationNotRequired("reason")]</c>, on the type or inherited, which records
/// that it is deliberately open and why;</item>
/// <item>it is a reviewed entry in <see cref="ReviewedUndeclaredRequests"/>, by its type's
/// <c>FullName</c>, for a request whose type the repo cannot annotate (one defined in a package).</item>
/// </list>
/// A request declaring both, or an <c>[AuthorizationNotRequired]</c> with an empty reason, always fails.
/// <para>
/// Opt in by adding a thin subclass per architecture test project: it supplies its
/// <see cref="TargetAssemblies"/>, its reviewed entries and a <see cref="MinimumScannedRequests"/>
/// non-vacuity floor. Nothing fails until a repo adds the subclass. The rule body is
/// <see cref="ArchitectureRules.AuthorizationDeclarationProblem"/>.
/// </para>
/// </summary>
public abstract class RequestAuthorizationDeclarationTestsBase
{
    /// <summary>The assemblies whose commands and queries are scanned.</summary>
    protected abstract IReadOnlyCollection<Assembly> TargetAssemblies { get; }

    /// <summary>
    /// Requests reviewed as needing no declaration, each by its type's <c>FullName</c>. Prefer
    /// <c>[AuthorizationNotRequired("reason")]</c> on the type; list a request here only when its type
    /// cannot carry the attribute. Empty by default.
    /// </summary>
    protected virtual IReadOnlyCollection<string> ReviewedUndeclaredRequests => [];

    /// <summary>
    /// Minimum number of concrete requests the scan must discover: a non-vacuity guard, so a renamed
    /// assembly cannot let the check pass without inspecting anything. Override to the repo's known count.
    /// </summary>
    protected virtual int MinimumScannedRequests => 1;

    /// <summary>
    /// Narrows the scan, for a target assembly that also holds requests outside the rule (test doubles,
    /// a sample). Every concrete request is scanned by default.
    /// </summary>
    /// <param name="request">A concrete command or query type.</param>
    /// <returns><see langword="true"/> to scan it.</returns>
    protected virtual bool IncludeRequest(Type request) => true;

    [Fact]
    public void Requests_DeclareTheirAuthorization()
    {
        var offenders = Requests()
            .Select(request => (Name: request.FullName!, Problem: ArchitectureRules.AuthorizationDeclarationProblem(request)))
            .Where(result => result.Problem is not null
                && !(result.Problem == ArchitectureRules.UndeclaredAuthorizationProblem
                    && ReviewedUndeclaredRequests.Contains(result.Name, StringComparer.Ordinal)))
            .Select(result => $"{result.Name} {result.Problem}")
            .Order(StringComparer.Ordinal)
            .ToList();

        offenders.Should().BeEmpty(
            "the authorization decorators gate only IRequiresPermission requests, so a request with no declaration runs for any caller on every hop but HTTP; implement IRequiresPermission, or mark it [AuthorizationNotRequired(\"reason\")] when it is deliberately open; offenders: {0}",
            string.Join("; ", offenders));
    }

    [Fact]
    public void ReviewedUndeclaredRequests_HaveNoStaleEntries()
    {
        var undeclared = UndeclaredRequests().ToHashSet(StringComparer.Ordinal);

        var stale = ReviewedUndeclaredRequests
            .Where(entry => !undeclared.Contains(entry))
            .ToList();

        stale.Should().BeEmpty(
            "an entry that no longer names a scanned request without a declaration (renamed, removed, or now declared) hides a later change behind a review that already happened; stale: {0}",
            string.Join("; ", stale));
    }

    [Fact]
    public void ScannedRequests_MeetTheFloor()
    {
        var count = Requests().Count();

        count.Should().BeGreaterThanOrEqualTo(
            MinimumScannedRequests,
            "the request set must actually be inspected (expected at least {0})",
            MinimumScannedRequests);
    }

    /// <summary>The concrete commands and queries the scan includes.</summary>
    /// <returns>The scanned request types.</returns>
    protected IEnumerable<Type> Requests() =>
        ArchitectureRules.CqrsRequestTypes(TargetAssemblies).Where(IncludeRequest);

    /// <summary>The <c>FullName</c> of every scanned request with neither declaration, ordered.</summary>
    /// <returns>The identifiers checked against <see cref="ReviewedUndeclaredRequests"/>.</returns>
    protected IEnumerable<string> UndeclaredRequests() =>
        Requests()
            .Where(request => ArchitectureRules.AuthorizationDeclarationProblem(request) == ArchitectureRules.UndeclaredAuthorizationProblem)
            .Select(request => request.FullName!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
}
