using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Governance.Contracts;

/// <summary>
/// The framework's own run of <see cref="CqrsContractTestsBase"/> over
/// <see cref="CommonArchitectureMap"/>: every Common request carrying a CQRS contract marker (the
/// internal commands, through <c>IInternalCommand : ICommand&lt;Result&gt;</c>) is handled with the
/// declared result type, so the internal-command dispatcher finds its handler.
/// </summary>
public sealed class CqrsContractTests : CqrsContractTestsBase
{
    protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();

    /// <summary>The framework's measured count of marked requests (its internal commands), so the scan stays non-vacuous.</summary>
    protected override int MinimumContracts => 3;
}
