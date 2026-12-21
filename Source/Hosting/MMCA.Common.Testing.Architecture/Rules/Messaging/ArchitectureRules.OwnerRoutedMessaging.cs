using MMCA.Common.Testing.Architecture.Metadata;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    private const string EventBusInterface = "MMCA.Common.Application.Interfaces.Events.IEventBus";
    private const string InternalCommandSchedulerInterface = "MMCA.Common.Application.InternalCommands.IInternalCommandScheduler";

    /// <summary>
    /// The owner-less members, by declaring type. The two public bus classes are listed beside the
    /// interface because a call through a variable typed as the class names the class, not the
    /// interface, as the callee's declaring type.
    /// </summary>
    private static readonly (string DeclaringType, string Member, string Label, string WayOut)[] OwnerlessMessagingMembers =
    [
        (EventBusInterface, "PublishAsync", "IEventBus.PublishAsync", "PublishForAsync<TOwner>"),
        ("MMCA.Common.Infrastructure.Messaging.InProcessEventBus", "PublishAsync", "InProcessEventBus.PublishAsync", "PublishForAsync<TOwner>"),
        ("MMCA.Common.Infrastructure.Messaging.BrokerEventBus", "PublishAsync", "BrokerEventBus.PublishAsync", "PublishForAsync<TOwner>"),
        (InternalCommandSchedulerInterface, "ScheduleAsync", "IInternalCommandScheduler.ScheduleAsync", "ScheduleForAsync<TOwner>"),
    ];

    /// <summary>
    /// Fitness rule for a host with a database per module: module code names the entity an
    /// integration event or a deferred command belongs with, by calling
    /// <c>IEventBus.PublishForAsync&lt;TOwner&gt;</c> and
    /// <c>IInternalCommandScheduler.ScheduleForAsync&lt;TOwner&gt;</c>, so the outbox row or the
    /// deferred-command row is written to the owner's database in the caller's transaction. A type
    /// that calls the owner-less <c>PublishAsync</c> or <c>ScheduleAsync</c> is reported unless it is
    /// listed in <paramref name="reviewedOwnerlessCallers"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The scan reads method bodies, so a call the compiler moved into a closure, a local function or
    /// an async state machine is reported under the type that wrote it. It reads the module layers of
    /// a map that declares modules and every layer otherwise, as the cryptography rule does.
    /// </para>
    /// <para>
    /// A reviewed entry that names no type making an owner-less call is reported as stale, so a
    /// renamed or corrected type cannot leave an entry that pre-approves a later one.
    /// </para>
    /// <para>
    /// What it cannot see: a call made through a type of the consumer's own that implements either
    /// interface is a call on that type, not on the interface, and is not reported; the type that
    /// forwards to the interface is.
    /// </para>
    /// </remarks>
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

        // One line per caller and member, whichever overload and however many call sites. The two
        // interfaces are left out: their own default members fall back to the owner-less call.
        var calls = CryptographyScanAssemblies(map)
            .SelectMany(assembly => MetadataModule.Load(assembly.Location).Types)
            .SelectMany(type => OwnerlessMessagingCallsIn(type).Select(call => (Caller: CryptographyOwner(type).ReflectionFullName, Call: call)))
            .Where(found => found.Caller is not (EventBusInterface or InternalCommandSchedulerInterface))
            .Distinct()
            .OrderBy(found => found.Caller, StringComparer.Ordinal)
            .ThenBy(found => found.Call, StringComparer.Ordinal)
            .ToList();
        var callers = calls.Select(found => found.Caller).ToHashSet(StringComparer.Ordinal);

        var violations = calls
            .Where(found => !reviewedOwnerlessCallers.Contains(found.Caller, StringComparer.Ordinal))
            .Select(found => $"  - {found.Caller} calls the owner-less {found.Call}, or list the type as a reviewed owner-less caller")
            .Concat(reviewedOwnerlessCallers
                .Where(entry => !callers.Contains(entry))
                .Order(StringComparer.Ordinal)
                .Select(entry => $"  - reviewed entry {entry} names no type making an owner-less publish or schedule (stale: remove it)"));

        ArchitectureAssert.NoViolations(
            violations,
            "Module code names the entity a publish or a deferred command belongs with");
    }

    private static IEnumerable<string> OwnerlessMessagingCallsIn(MetadataType type) =>
        type.Methods
            .Where(method => method.HasBody)
            .SelectMany(method => method.Instructions)
            .Select(instruction => instruction.Operand)
            .OfType<MethodOperand>()
            .SelectMany(callee => OwnerlessMessagingMembers.Where(member =>
                string.Equals(callee.DeclaringType.FullName, member.DeclaringType, StringComparison.Ordinal)
                && string.Equals(callee.Name, member.Member, StringComparison.Ordinal)))
            .Select(member => $"{member.Label}: call {member.WayOut} to name the entity it belongs with");
}
