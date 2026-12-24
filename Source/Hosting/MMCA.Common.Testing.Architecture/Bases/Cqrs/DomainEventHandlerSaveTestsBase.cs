namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Domain-event-handler purity fitness function: a handler must not persist. Dispatch happens after
/// <c>SaveChangesAsync</c> (and after commit inside a <c>ITransactional</c> command), so a handler
/// that saves opens a second write in the middle of the first one: it re-enters the change tracker,
/// can raise a fresh event cascade, and persists work the outer transaction may still roll back.
/// Handlers mutate state and let the owning unit of work flush it; an independent write belongs on
/// the outbox.
/// <para>
/// The rule is TRANSITIVE: it walks the call graph out of every handler method, so the common real
/// shape (handler to a domain service to <c>SaveChangesAsync</c>) is caught, not just a save typed
/// into the handler itself.
/// </para>
/// <para>
/// Adoption in a repo with an existing cascade: subclass, run once, and move each reported type into
/// <see cref="AllowedSavingTypes"/> with a comment recording why the save is accepted for now. An
/// entry both silences the type and stops the walk from descending into it, so the list stays a
/// reviewed inventory of the deliberate exceptions rather than a mute button.
/// </para>
/// </summary>
public abstract class DomainEventHandlerSaveTestsBase
{
    protected abstract IArchitectureMap Map { get; }

    /// <summary>
    /// The framework types the walk never descends into, whatever the repo lists; the fact unions them
    /// with <see cref="AllowedSavingTypes"/>. Exactly the framework's by-design writes: the two
    /// <c>IEventBus</c> implementations, whose outbox write IS the integration-event publish (a handler
    /// publishing an event is not the defect this rule hunts), and the process-manager step base
    /// <c>ProcessDomainEventHandlerBase</c>, which opens its own scope and runs each step in its own
    /// transaction (its subclasses' step overrides are still walked as handlers in their own right).
    /// Every other framework type is walked, so a handler that reaches a save through a framework
    /// helper (the internal-command scheduler, the audit-trail writer, the inbox store) is reported
    /// like any other.
    /// </summary>
    public static IReadOnlyList<string> FrameworkWalkExclusions { get; } =
    [
        "MMCA.Common.Infrastructure.Messaging.BrokerEventBus",
        "MMCA.Common.Infrastructure.Messaging.InProcessEventBus",
        "MMCA.Common.Application.ProcessManagers.ProcessDomainEventHandlerBase",
    ];

    /// <summary>
    /// The repo's own type full names (<c>MMCA.X.Engagement.Application.Points.PointsAwarder</c>) or
    /// namespace prefixes (<c>MMCA.X.Engagement.Application.Points</c>) that are neither reported nor
    /// walked into, each a reviewed exception. Empty by default: the framework's deliberate
    /// exclusions are <see cref="FrameworkWalkExclusions"/>, applied whatever this returns, so a repo
    /// never restates them. A handler calling a save DIRECTLY is reported whatever either list holds.
    /// </summary>
    protected virtual IReadOnlyCollection<string> AllowedSavingTypes => [];

    /// <summary>
    /// How many calls deep the walk goes out of a handler method. Seven covers the realistic
    /// handler to service to helper to transaction chain while keeping the scan fast; raise it in a
    /// repo with deeper delegation, at the cost of a longer run.
    /// </summary>
    protected virtual int MaxCallDepth => 7;

    [Fact]
    public void DomainEventHandlers_ShouldNotReach_SaveChanges() =>
        ArchitectureRules.DomainEventHandlersDoNotSave(
            Map,
            [.. FrameworkWalkExclusions, .. AllowedSavingTypes],
            MaxCallDepth);
}
