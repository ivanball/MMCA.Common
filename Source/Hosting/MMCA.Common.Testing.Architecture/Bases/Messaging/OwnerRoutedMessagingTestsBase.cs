namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Opt-in fitness function for a host that keeps a database per module in ONE process: every
/// integration event published and every deferred command scheduled by module code names the entity
/// it belongs with (<c>IEventBus.PublishForAsync&lt;TOwner&gt;</c>,
/// <c>IInternalCommandScheduler.ScheduleForAsync&lt;TOwner&gt;</c>), so its row is written to that
/// entity's database in the caller's transaction. The owner-less <c>PublishAsync</c> and
/// <c>ScheduleAsync</c> write to the one configured source, which in such a host is a second commit:
/// a stop between the two keeps the entity change with no event, or no deferred command.
/// </summary>
/// <remarks>
/// A host with one database, or one host per service, does not need this base: there the configured
/// source IS the entity's. A call that belongs with no entity is listed in
/// <see cref="ReviewedOwnerlessCallers"/>.
/// </remarks>
public abstract class OwnerRoutedMessagingTestsBase
{
    /// <summary>Gets the repo's architecture map.</summary>
    protected abstract IArchitectureMap Map { get; }

    /// <summary>
    /// Gets the type full names reviewed and allowed to call the owner-less <c>PublishAsync</c> or
    /// <c>ScheduleAsync</c>. Empty by default. An entry that names no type making such a call fails,
    /// so the list cannot keep a dead entry.
    /// </summary>
    protected virtual IReadOnlyCollection<string> ReviewedOwnerlessCallers => [];

    /// <summary>Module code names the owner of every publish and every schedule.</summary>
    [Fact]
    public void Publishes_and_schedules_name_the_entity_they_belong_with() =>
        ArchitectureRules.PublishesAndSchedulesNameTheirOwner(Map, ReviewedOwnerlessCallers);
}
