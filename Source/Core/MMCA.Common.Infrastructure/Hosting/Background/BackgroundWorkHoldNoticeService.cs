using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.Infrastructure.Hosting.Background;

/// <summary>
/// Keeps a hold on background work from being forgotten: a Warning when the program starts, whenever the
/// held kinds change and every hour while anything is held, and one line when the hold ends. While
/// <see cref="BackgroundWorkKinds.Sweeps"/> is held a second Warning names each registered
/// <see cref="PeriodicBackgroundService"/> without a <c>WorkHold</c>, because the hold does not reach it.
/// </summary>
/// <param name="hold">The hold.</param>
/// <param name="services">The root provider, asked for the registered hosted services once the host runs.</param>
/// <param name="logger">Logger for the notice.</param>
/// <param name="timeProvider">Clock of the reminder; <see cref="TimeProvider.System"/> when none is registered.</param>
internal sealed partial class BackgroundWorkHoldNoticeService(
    IBackgroundWorkHold hold,
    IServiceProvider services,
    ILogger<BackgroundWorkHoldNoticeService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    /// <summary>How often the Warning is repeated while something is held.</summary>
    internal static readonly TimeSpan RemindAfter = TimeSpan.FromHours(1);

    /// <summary>
    /// How long the notice waits before it asks again while nothing is held, so a hold that reads a
    /// database costs next to nothing in normal operation. Each worker reports its own hold at once.
    /// </summary>
    internal static readonly TimeSpan AskAgainWhileNothingIsHeld = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        BackgroundWorkHoldReading? reported = null;
        var remindAt = DateTimeOffset.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var reading = await BackgroundWorkHoldReading.ReadAsync(() => hold, stoppingToken).ConfigureAwait(false);
                var isHeld = reading.Held != BackgroundWorkKinds.None;
                var now = _timeProvider.GetUtcNow();

                if (isHeld && (now >= remindAt || IsAnotherAnswer(reported, reading)))
                {
                    Warn(reading);
                    remindAt = now + RemindAfter;
                }
                else if (!isHeld && reported is not null)
                {
                    LogHoldEnded(logger);
                    remindAt = DateTimeOffset.MinValue;
                }

                reported = isHeld ? reading : null;

                await Task.Delay(
                    isHeld ? BackgroundWorkGate.AskAgainAfter : AskAgainWhileNothingIsHeld,
                    _timeProvider,
                    stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private static bool IsAnotherAnswer(BackgroundWorkHoldReading? reported, BackgroundWorkHoldReading reading) =>
        reported is null
        || reported.Held != reading.Held
        || reported.Failure is null != reading.Failure is null;

    private void Warn(BackgroundWorkHoldReading reading)
    {
        if (reading.Failure is { } failure)
        {
            LogHoldUnreadable(logger, reading.Held, failure);
        }
        else
        {
            LogHeld(logger, reading.Held);
        }

        if (!reading.Holds(BackgroundWorkKinds.Sweeps))
        {
            return;
        }

        string[] notHeld =
        [
            .. services.GetServices<IHostedService>()
                .OfType<PeriodicBackgroundService>()
                .Where(service => !service.HasWorkHold && !service.RunsDuringHold)
                .Select(service => service.GetType().Name)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal),
        ];

        if (notHeld.Length > 0)
        {
            var names = string.Join(", ", notHeld);
            LogSweepsWithoutHold(logger, names);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background work is on hold: {Kinds}. It stays undone until the hold is lifted")]
    private static partial void LogHeld(ILogger logger, BackgroundWorkKinds kinds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Whether background work is on hold could not be read, so it is held: {Kinds}")]
    private static partial void LogHoldUnreadable(ILogger logger, BackgroundWorkKinds kinds, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sweeps are on hold, but the hold does not reach these periodic services, which return no WorkHold: {Services}")]
    private static partial void LogSweepsWithoutHold(ILogger logger, string services);

    [LoggerMessage(Level = LogLevel.Information, Message = "The hold on background work has ended; all of it goes on")]
    private static partial void LogHoldEnded(ILogger logger);
}
