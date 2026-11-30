using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Architecture.Tests.CqrsContractFixtures;

/// <summary>
/// Compiled CQRS contract shapes for <c>CqrsContractFitnessTests</c>: an internal command (which
/// declares <c>ICommand&lt;Result&gt;</c> through <see cref="IInternalCommand"/>) whose handler
/// returns <c>Result&lt;int&gt;</c>, the mismatch the internal-command dispatcher would only find
/// in production, and one whose handler agrees with the contract.
/// </summary>
internal sealed record ReindexCatalogInternalCommand : IInternalCommand;

/// <summary>Declares the wrong result type: the dispatcher resolves ICommandHandler&lt;T, Result&gt; and finds nothing.</summary>
internal sealed class ReindexCatalogInternalCommandHandler : ICommandHandler<ReindexCatalogInternalCommand, Result<int>>
{
    public Task<Result<int>> HandleAsync(ReindexCatalogInternalCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success(0));
}

/// <summary>An internal command whose handler agrees with the contract.</summary>
internal sealed record ArchiveCatalogInternalCommand : IInternalCommand;

/// <summary>Returns the declared <c>Result</c>: the rule must stay silent about it.</summary>
internal sealed class ArchiveCatalogInternalCommandHandler : ICommandHandler<ArchiveCatalogInternalCommand, Result>
{
    public Task<Result> HandleAsync(ArchiveCatalogInternalCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Success());
}
