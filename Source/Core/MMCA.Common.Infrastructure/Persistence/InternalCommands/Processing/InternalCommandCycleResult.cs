namespace MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;

/// <summary>
/// Outcome of one internal-command polling cycle, used by <see cref="InternalCommandProcessor"/> and
/// <see cref="InternalCommandLaneProcessor"/> to decide how long to wait before the next one.
/// </summary>
/// <param name="HasMoreDueWork">
/// Whether the due part of the fetch filled a whole batch and at least one claimed row made
/// progress (completed or dead-lettered), so more due rows may be waiting and the processor
/// re-polls immediately. The progress requirement prevents hot-spinning when an entire batch fails
/// and stays due. A dedicated lane also counts rows charged to a cooling receiver as progress, and
/// re-polls whenever it released claimed rows that never started (a release happens only after the
/// start budget elapsed, so this cannot spin).
/// </param>
/// <param name="EarliestUpcoming">
/// The <see cref="InternalCommandMessage.ScheduledOn"/> of the oldest row that is not yet due, or
/// <see langword="null"/> when none is waiting. The processor smart-waits until that instant instead
/// of sleeping the full polling interval.
/// </param>
internal readonly record struct InternalCommandCycleResult(bool HasMoreDueWork, DateTime? EarliestUpcoming);
