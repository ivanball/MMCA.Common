using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Hosting.Background;

namespace MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;

/// <content>
/// Which command types a cycle drains: never one a dedicated lane owns, and while
/// <see cref="BackgroundWorkKinds.InternalCommands"/> is held only those the hold allows.
/// </content>
public sealed partial class InternalCommandProcessor
{
    private readonly BackgroundWorkGate _gate = new(
        scopeFactory, BackgroundWorkKinds.InternalCommands, nameof(InternalCommandProcessor), timeProvider, logger);

    /// <summary>
    /// The command types the registered dedicated lanes own, which the fetch and the count exclude; empty
    /// when no lane is registered, null until the first cycle (see <see cref="GetExcludedCommandTypes"/>).
    /// </summary>
    private string[]? _excludedCommandTypes;

    /// <summary>Waits while the queue is held, unless the hold allows a command this loop drains.</summary>
    private Task<BackgroundWorkTurn> WaitForTurnAsync(CancellationToken cancellationToken) =>
        _gate.WaitForTurnAsync(
            allowed => allowed.Any(type => !GetExcludedCommandTypes().Contains(type, StringComparer.Ordinal)),
            cancellationToken);

    private async Task<(bool HasMoreWork, DateTime? EarliestUpcoming)> RunCycleAsync(
        BackgroundWorkTurn turn,
        CancellationToken cancellationToken)
    {
        var cycle = await ProcessDueCommandsAsync(cancellationToken, turn.OnlyCommands).ConfigureAwait(false);
        return (cycle.HasMoreDueWork, cycle.EarliestUpcoming);
    }

    /// <summary>
    /// Narrows the pending rows to this cycle's command types. Without a lane and without a hold the
    /// fetch and the count are exactly the pending predicate.
    /// </summary>
    private Func<IQueryable<InternalCommandMessage>, IQueryable<InternalCommandMessage>> SliceFor(IReadOnlyCollection<string>? onlyCommands)
    {
        var excluded = GetExcludedCommandTypes();
        string[]? allowed = onlyCommands is null ? null : [.. onlyCommands];
        return rows =>
        {
            var slice = excluded.Length == 0 ? rows : rows.Where(c => !excluded.Contains(c.CommandType));
            return allowed is null ? slice : slice.Where(c => allowed.Contains(c.CommandType));
        };
    }

    /// <summary>
    /// The command types dedicated lanes drain instead of this loop, or none when no lane is
    /// registered (the default, under which the fetch and the count are exactly the pending
    /// predicate). Read once, on the first cycle, from a scope, so a lane registered before or after
    /// this processor is seen either way.
    /// </summary>
    private string[] GetExcludedCommandTypes()
    {
        if (_excludedCommandTypes is null)
        {
            using var scope = scopeFactory.CreateScope();
            _excludedCommandTypes = [.. scope.ServiceProvider.GetServices<InternalCommandLaneOwnership>().Select(o => o.CommandType)];
        }

        return _excludedCommandTypes;
    }
}
