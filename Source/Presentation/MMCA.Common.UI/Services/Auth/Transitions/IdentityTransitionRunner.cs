using Microsoft.Extensions.Logging;

namespace MMCA.Common.UI.Services.Auth.Transitions;

/// <summary>
/// Runs the registered <see cref="IIdentityTransitionParticipant"/>s for one transition, each isolated:
/// a participant that throws, cancels or runs past its bound is logged and skipped, so
/// it can neither stop the participants after it nor fail or hold up the sign-in or sign-out it follows.
/// </summary>
internal static partial class IdentityTransitionRunner
{
    /// <summary>Runs every participant in order; never throws.</summary>
    /// <param name="participants">The participants to run.</param>
    /// <param name="transition">The transition that happened.</param>
    /// <param name="timeout">The bound on each participant.</param>
    /// <param name="logger">Logs a failed participant; optional.</param>
    /// <returns>A task that completes once every participant ran, failed or was abandoned.</returns>
    public static async Task RunAsync(
        IReadOnlyList<IIdentityTransitionParticipant> participants,
        IdentityTransition transition,
        TimeSpan timeout,
        ILogger? logger)
    {
        foreach (var participant in participants)
        {
            // No ConfigureAwait(false): each participant resumes on the caller's context (the renderer's,
            // on sign-in and sign-out), which is where renderer-bound state can be touched safely.
            await RunOneAsync(participant, transition, timeout, logger);
        }
    }

    private static async Task RunOneAsync(
        IIdentityTransitionParticipant participant,
        IdentityTransition transition,
        TimeSpan timeout,
        ILogger? logger)
    {
        try
        {
            using var bound = new CancellationTokenSource(timeout);

            // WaitAsync as well as the token: a participant that ignores cancellation still cannot hold
            // the transition past the bound.
            await participant.OnIdentityTransitionAsync(transition, bound.Token).WaitAsync(timeout);
        }
#pragma warning disable CA1031 // Do not catch general exception types: one participant must not stop the others
        catch (Exception exception)
#pragma warning restore CA1031
        {
            if (logger is not null)
            {
                LogParticipantFailed(logger, participant.GetType().Name, transition, exception);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Identity-transition participant {Participant} failed on {Transition}; the other participants still ran.")]
    private static partial void LogParticipantFailed(ILogger logger, string participant, IdentityTransition transition, Exception exception);
}
