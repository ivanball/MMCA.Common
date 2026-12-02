namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// CQRS contract fitness function: every request that declares its result type through a contract
/// marker (<c>ICommand&lt;TResult&gt;</c>, <c>IQuery&lt;TResult&gt;</c>, and so every
/// <c>IInternalCommand</c>, which declares <c>ICommand&lt;Result&gt;</c>) is handled by a handler of
/// the same kind returning that type. The internal-command dispatcher resolves
/// <c>ICommandHandler&lt;TCommand, Result&gt;</c> at run time, so without this gate a handler
/// declared as <c>ICommandHandler&lt;TCommand, Result&lt;int&gt;&gt;</c> surfaces only in production
/// (see <see cref="ArchitectureRules.CqrsContractsMatchHandlers"/>).
/// </summary>
/// <remarks>
/// Subclass it next to your repo's other architecture tests, supplying the same <see cref="Map"/>.
/// A request with no marker is not judged, so a repo with no marked requests passes unless it raises
/// <see cref="MinimumContracts"/>.
/// </remarks>
public abstract class CqrsContractTestsBase
{
    protected abstract IArchitectureMap Map { get; }

    /// <summary>
    /// Minimum number of marked requests (<c>ICommand&lt;TResult&gt;</c> / <c>IQuery&lt;TResult&gt;</c>,
    /// every <c>IInternalCommand</c> included) the scan must find across the map's assemblies, so a
    /// map that drops a module's Application assembly cannot let the rule pass without reading
    /// anything. Defaults to 0 (no floor); raise it to the repo's known count.
    /// </summary>
    protected virtual int MinimumContracts => 0;

    [Fact]
    public void CqrsContracts_AreDiscovered_GateIsNotVacuous() =>
        ArchitectureRules.CqrsContractCount(Map).Should().BeGreaterThanOrEqualTo(
            MinimumContracts,
            because: "the CQRS contract rule must actually read the repo's marked requests; finding fewer means the map omits a module assembly and the rule passes without reading anything");

    [Fact]
    public void CqrsContracts_ShouldMatch_TheirHandlers() => ArchitectureRules.CqrsContractsMatchHandlers(Map);
}
