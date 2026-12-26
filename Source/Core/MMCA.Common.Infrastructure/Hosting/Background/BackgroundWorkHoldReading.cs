using MMCA.Common.Application.Interfaces;

namespace MMCA.Common.Infrastructure.Hosting.Background;

/// <summary>
/// One answer of an <see cref="IBackgroundWorkHold"/>. The only place that calls it, so the rule that an
/// answer which cannot be read holds everything is written once.
/// </summary>
/// <param name="Held">The held kinds; every kind when the hold could not be read.</param>
/// <param name="AllowedCommands">The command types that run while internal commands are held.</param>
/// <param name="Failure">Why the hold could not be read, or <see langword="null"/>.</param>
internal sealed record BackgroundWorkHoldReading(
    BackgroundWorkKinds Held,
    IReadOnlyCollection<string> AllowedCommands,
    Exception? Failure)
{
    private static readonly BackgroundWorkHoldReading NothingHeld = new(BackgroundWorkKinds.None, [], Failure: null);

    /// <summary>Whether <paramref name="kind"/> is held.</summary>
    /// <param name="kind">One kind of work.</param>
    /// <returns><see langword="true"/> when it is held.</returns>
    public bool Holds(BackgroundWorkKinds kind) => (Held & kind) != BackgroundWorkKinds.None;

    /// <summary>Asks the hold.</summary>
    /// <param name="findHold">Finds the hold; without one nothing is held. A failure to find it holds too.</param>
    /// <param name="cancellationToken">Cancelled when the host stops; that cancellation is rethrown.</param>
    /// <returns>The answer.</returns>
    public static async ValueTask<BackgroundWorkHoldReading> ReadAsync(Func<IBackgroundWorkHold?> findHold, CancellationToken cancellationToken)
    {
        var held = BackgroundWorkKinds.All;
        try
        {
            if (findHold() is not { } hold)
            {
                return NothingHeld;
            }

            held = await hold.GetHeldAsync(cancellationToken).ConfigureAwait(false);
            return held == BackgroundWorkKinds.None
                ? NothingHeld
                : new BackgroundWorkHoldReading(held, hold.CommandsAllowedWhileHeld, Failure: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A hold that cannot be read holds: the failure is part of the answer, and the callers log it
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Without a readable list no command is allowed.
            return new BackgroundWorkHoldReading(held, [], ex);
        }
    }
}
