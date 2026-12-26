using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Hosting.Background;

namespace MMCA.Common.Infrastructure.Scheduling;

/// <content>
/// The scheduler under a hold: while <see cref="BackgroundWorkKinds.ScheduledJobs"/> is held no cycle
/// starts, so no schedule is registered and no job is claimed.
/// </content>
public sealed partial class ScheduledJobRunner
{
    private readonly BackgroundWorkGate _gate = new(
        scopeFactory, BackgroundWorkKinds.ScheduledJobs, nameof(ScheduledJobRunner), timeProvider ?? TimeProvider.System, logger);

    private async Task<DateTime?> RunCycleWhenNotHeldAsync(CancellationToken stoppingToken)
    {
        await _gate.WaitForTurnAsync(mayRunWhileHeld: null, stoppingToken).ConfigureAwait(false);
        return await RunCycleAsync(stoppingToken).ConfigureAwait(false);
    }
}
