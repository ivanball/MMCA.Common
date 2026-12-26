using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Hosting.Background;

namespace MMCA.Common.Infrastructure.Messaging.Transports.PostgreSql;

/// <content>The receiver under a hold on background work.</content>
internal sealed partial class PostgreSqlReceiver
{
    /// <summary>
    /// Gets the gate the receiver passes before it takes its first message, or <see langword="null"/>.
    /// While <see cref="BackgroundWorkKinds.Receivers"/> is held its queue is prepared, so messages sent
    /// meanwhile are kept, and none is taken. A receiver that already runs goes on until the next start.
    /// </summary>
    internal BackgroundWorkGate? StartGate { get; init; }

    /// <returns><see langword="false"/> when the host stopped first.</returns>
    private async Task<bool> WaitWhileHeldAsync(CancellationToken stoppingToken) =>
        StartGate is not { } gate || await gate.WaitUntilLiftedAsync(stoppingToken).ConfigureAwait(false);
}
