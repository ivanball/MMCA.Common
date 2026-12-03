namespace MMCA.Common.Application.InternalCommands;

/// <summary>
/// What an <see cref="IInternalCommandDeadLetterHandler{TCommand}"/> is told about a dead-lettered
/// command: which row, why, and after how many attempts.
/// </summary>
/// <param name="CommandId">The id of the dead-lettered row.</param>
/// <param name="Reason">
/// The machine-readable reason, the same value the dead-letter counter is tagged with:
/// <c>attempts_exhausted</c> or <c>handler_missing</c>.
/// </param>
/// <param name="Error">The failure recorded on the row (truncated to the column width).</param>
/// <param name="Attempts">The attempts made, the final one included.</param>
public sealed record InternalCommandDeadLetterNotice(
    Guid CommandId,
    string Reason,
    string Error,
    int Attempts);
