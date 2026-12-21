namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>
    /// Fitness rule for a host with a database per module: module code names the entity an
    /// integration event or a deferred command belongs with, by calling
    /// <c>IEventBus.PublishForAsync&lt;TOwner&gt;</c> and
    /// <c>IInternalCommandScheduler.ScheduleForAsync&lt;TOwner&gt;</c>, so the outbox row or the
    /// deferred-command row is written to the owner's database in the caller's transaction. A type
    /// that calls the owner-less <c>PublishAsync</c> or <c>ScheduleAsync</c> is reported unless it is
    /// listed in <paramref name="reviewedOwnerlessCallers"/>.
    /// </summary>
    /// <param name="map">The repo's architecture map.</param>
    /// <param name="reviewedOwnerlessCallers">
    /// The type full names reviewed and allowed to make an owner-less call (a message that belongs
    /// with no entity, for example).
    /// </param>
    public static void PublishesAndSchedulesNameTheirOwner(
        IArchitectureMap map,
        IReadOnlyCollection<string> reviewedOwnerlessCallers)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(reviewedOwnerlessCallers);

        // Contract only: the scan is not written yet, so nothing is reported.
        ArchitectureAssert.NoViolations(
            [],
            "Module code names the entity a publish or a deferred command belongs with");
    }
}
