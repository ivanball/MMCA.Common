using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Tests.Scheduling;
using MMCA.Common.Infrastructure.Tests.TestDoubles;

namespace MMCA.Common.Infrastructure.Tests.Hosting.Background;

/// <summary>
/// Drives one background service through a hold on a fake clock, without ever restarting it.
/// </summary>
internal static class HeldLoop
{
    /// <summary>
    /// Advances the clock until the hold was asked <paramref name="times"/> more times. A loop asks
    /// before every cycle, so the cycle before the last question is complete when this returns.
    /// </summary>
    /// <param name="clock">The clock the service waits on.</param>
    /// <param name="hold">The hold it asks.</param>
    /// <param name="times">How many questions to wait for.</param>
    /// <returns>The task.</returns>
    public static Task UntilAskedAsync(FakeTimeProvider clock, HoldSwitch hold, int times) =>
        FakeClockLoop.AdvanceUntilAsync(clock, BackgroundWorkGate.AskAgainAfter, hold.WhenReadAsync(times));

    /// <summary>Starts the service and lets it ask three times.</summary>
    /// <param name="service">The service.</param>
    /// <param name="clock">The clock it waits on.</param>
    /// <param name="hold">The hold it asks.</param>
    /// <returns>The task.</returns>
    public static async Task StartAndAskAsync(BackgroundService service, FakeTimeProvider clock, HoldSwitch hold)
    {
        await service.StartAsync(TestContext.Current.CancellationToken);
        await UntilAskedAsync(clock, hold, 3);
    }
}
