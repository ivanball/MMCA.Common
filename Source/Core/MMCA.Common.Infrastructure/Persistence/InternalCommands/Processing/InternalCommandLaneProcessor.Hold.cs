using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Hosting.Background;

namespace MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;

/// <content>
/// The lane under a hold: it waits while <see cref="BackgroundWorkKinds.InternalCommands"/> is held,
/// unless the hold allows the lane's command type.
/// </content>
internal sealed partial class InternalCommandLaneProcessor
{
    private readonly BackgroundWorkGate _gate = new(
        scopeFactory, BackgroundWorkKinds.InternalCommands, $"{nameof(InternalCommandLaneProcessor)} {lane.Name}", timeProvider, logger);

    private Task<BackgroundWorkTurn> WaitForTurnAsync(CancellationToken cancellationToken) =>
        _gate.WaitForTurnAsync(allowed => allowed.Contains(lane.CommandType, StringComparer.Ordinal), cancellationToken);

    // The lane drains one command type, so a turn the hold granted needs no narrowing.
    private async Task<(bool HasMoreWork, DateTime? EarliestUpcoming)> RunCycleAsync(
        BackgroundWorkTurn turn,
        CancellationToken cancellationToken)
    {
        var cycle = await ProcessDueCommandsAsync(cancellationToken).ConfigureAwait(false);
        return (cycle.HasMoreDueWork, cycle.EarliestUpcoming);
    }
}
