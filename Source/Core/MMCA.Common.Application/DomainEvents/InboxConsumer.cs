using System.Collections.Concurrent;
using System.Reflection;
using MMCA.Common.Domain.Attributes;

namespace MMCA.Common.Application.DomainEvents;

/// <summary>
/// Names the consumer half of an inbox key (message id plus consumer, ADR-021): the identity under
/// which one integration event handler records that it processed one message.
/// <para>
/// The broker consumer and <see cref="ScopedIntegrationEventHandlerBase{TIntegrationEvent}"/> both
/// call <see cref="NameOf"/> on the same handler type, so the row a handler stages in its own scope
/// and the row the consumer records after it are the same key.
/// </para>
/// </summary>
public static class InboxConsumer
{
    /// <summary>Names resolved so far, per handler type; the attribute lookup is reflection.</summary>
    private static readonly ConcurrentDictionary<Type, string> Names = new();

    /// <summary>Inbox event names resolved so far, per event type.</summary>
    private static readonly ConcurrentDictionary<Type, string> EventNames = new();

    /// <summary>
    /// Returns the inbox consumer name of <paramref name="handlerType"/>: its
    /// <see cref="InboxConsumerNameAttribute"/> value when declared, otherwise its full type name
    /// (truncated to <see cref="InboxConsumerNameAttribute.MaxLength"/>, which only a pathological
    /// generic name reaches).
    /// </summary>
    /// <param name="handlerType">The concrete handler type.</param>
    /// <returns>The stable consumer name, never empty.</returns>
    public static string NameOf(Type handlerType)
    {
        ArgumentNullException.ThrowIfNull(handlerType);

        return Names.GetOrAdd(handlerType, static type =>
        {
            var declared = type.GetCustomAttribute<InboxConsumerNameAttribute>(inherit: false)?.Name;
            if (declared is not null)
                return declared;

            var fullName = type.FullName ?? type.Name;
            return fullName.Length <= InboxConsumerNameAttribute.MaxLength
                ? fullName
                : fullName[..InboxConsumerNameAttribute.MaxLength];
        });
    }

    /// <summary>
    /// Returns the event half of an inbox row's diagnostics: the event's <see cref="EventNameAttribute"/>
    /// value when declared, otherwise its short type name. The same rule the broker consumer applies
    /// (Infrastructure's <c>EventNameResolver.GetInboxName</c>), restated here because the
    /// Application layer cannot reach it.
    /// </summary>
    /// <param name="eventType">The integration event type.</param>
    /// <returns>The inbox event name.</returns>
    internal static string EventNameOf(Type eventType) =>
        EventNames.GetOrAdd(
            eventType,
            static type => type.GetCustomAttribute<EventNameAttribute>(inherit: false)?.Name ?? type.Name);
}
