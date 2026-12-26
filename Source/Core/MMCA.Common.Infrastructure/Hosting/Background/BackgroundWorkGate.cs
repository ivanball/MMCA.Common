using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.Infrastructure.Hosting.Background;

/// <summary>
/// The one wait for a held kind of background work: every loop and every receiver passes it before it
/// takes work. While the kind is held it asks the hold again every <see cref="AskAgainAfter"/>. It writes
/// one line when its worker starts to wait, when the hold cannot be read, and when the worker goes on,
/// never one per question.
/// </summary>
/// <param name="findHold">Finds the hold, or returns <see langword="null"/> when nothing holds the worker.</param>
/// <param name="kind">The kind of work the worker does.</param>
/// <param name="worker">The worker's name, for its log lines.</param>
/// <param name="timeProvider">Clock of the wait between two questions.</param>
/// <param name="logger">The worker's logger.</param>
internal sealed partial class BackgroundWorkGate(
    Func<IBackgroundWorkHold?> findHold,
    BackgroundWorkKinds kind,
    string worker,
    TimeProvider timeProvider,
    ILogger logger)
{
    /// <summary>Initializes a new instance of the <see cref="BackgroundWorkGate"/> class over the hold the host registered.</summary>
    /// <param name="scopeFactory">The worker's scope factory, see <see cref="FindHold"/>.</param>
    /// <param name="kind">The kind of work the worker does.</param>
    /// <param name="worker">The worker's name, for its log lines.</param>
    /// <param name="timeProvider">Clock of the wait between two questions.</param>
    /// <param name="logger">The worker's logger.</param>
    public BackgroundWorkGate(
        IServiceScopeFactory scopeFactory,
        BackgroundWorkKinds kind,
        string worker,
        TimeProvider timeProvider,
        ILogger logger)
        : this(() => FindHold(scopeFactory), kind, worker, timeProvider, logger)
    {
    }

    /// <summary>How long a held worker waits before it asks the hold again.</summary>
    internal static readonly TimeSpan AskAgainAfter = TimeSpan.FromSeconds(5);

    private bool _isHeld;
    private bool _isUnreadable;

    /// <summary>Builds the gate a message receiver passes before it takes its first message.</summary>
    /// <param name="services">The host's services.</param>
    /// <param name="receiver">The receiver's name, for its log lines.</param>
    /// <param name="logger">The receiver's logger.</param>
    /// <returns>The gate.</returns>
    public static BackgroundWorkGate ForReceiver(IServiceProvider services, string receiver, ILogger logger) =>
        new(
            services.GetService<IBackgroundWorkHold>,
            BackgroundWorkKinds.Receivers,
            receiver,
            services.GetService<TimeProvider>() ?? TimeProvider.System,
            logger);

    /// <summary>
    /// Finds the registered hold through a scope, as the shared command loop finds its lanes: the public
    /// background services keep their constructors, and a host without a hold is simply not held.
    /// </summary>
    /// <param name="scopeFactory">The scope factory.</param>
    /// <returns>The hold (a singleton, so it outlives the scope), or <see langword="null"/>.</returns>
    public static IBackgroundWorkHold? FindHold(IServiceScopeFactory scopeFactory)
    {
        using var scope = scopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<IBackgroundWorkHold>();
    }

    /// <summary>Waits until the worker may take work, and says what it may take.</summary>
    /// <param name="mayRunWhileHeld">
    /// Whether the worker has anything to do for the given allowed command types while its kind is held;
    /// <see langword="null"/> for a worker that never runs while held.
    /// </param>
    /// <param name="cancellationToken">Ends the wait when the host stops.</param>
    /// <returns>What the next cycle may do.</returns>
    public async Task<BackgroundWorkTurn> WaitForTurnAsync(
        Func<IReadOnlyCollection<string>, bool>? mayRunWhileHeld,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var reading = await BackgroundWorkHoldReading.ReadAsync(findHold, cancellationToken).ConfigureAwait(false);
            Report(reading);
            if (!reading.Holds(kind))
            {
                return default;
            }

            if (mayRunWhileHeld is not null && mayRunWhileHeld(reading.AllowedCommands))
            {
                return new BackgroundWorkTurn(reading.AllowedCommands);
            }

            await Task.Delay(AskAgainAfter, timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until the kind is not held, for a worker that asks once before it starts.</summary>
    /// <param name="stoppingToken">Ends the wait when the host stops.</param>
    /// <returns><see langword="false"/> when the host stopped first.</returns>
    public async Task<bool> WaitUntilLiftedAsync(CancellationToken stoppingToken)
    {
        try
        {
            await WaitForTurnAsync(mayRunWhileHeld: null, stoppingToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Writes one line per change of the answer.</summary>
    private void Report(BackgroundWorkHoldReading reading)
    {
        if (reading.Failure is { } failure)
        {
            if (!_isUnreadable)
            {
                LogUnreadable(logger, worker, failure);
            }
        }
        else if (reading.Holds(kind) && (!_isHeld || _isUnreadable))
        {
            LogHeld(logger, worker, kind);
        }

        if (_isHeld && !reading.Holds(kind))
        {
            LogGoesOn(logger, worker, kind);
        }

        _isUnreadable = reading.Failure is not null;
        _isHeld = reading.Holds(kind);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Worker} is held back: background work of the kind {Kind} is on hold, and only work that is allowed meanwhile runs")]
    private static partial void LogHeld(ILogger logger, string worker, BackgroundWorkKinds kind);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Worker} could not read whether background work is on hold and stays held until it can")]
    private static partial void LogUnreadable(ILogger logger, string worker, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Worker} goes on: the hold on background work of the kind {Kind} has ended")]
    private static partial void LogGoesOn(ILogger logger, string worker, BackgroundWorkKinds kind);
}

/// <summary>What a background loop may do in its next cycle.</summary>
/// <param name="OnlyCommands">
/// The command types the cycle is limited to because internal commands are held, or
/// <see langword="null"/> when nothing limits it.
/// </param>
internal readonly record struct BackgroundWorkTurn(IReadOnlyCollection<string>? OnlyCommands);
