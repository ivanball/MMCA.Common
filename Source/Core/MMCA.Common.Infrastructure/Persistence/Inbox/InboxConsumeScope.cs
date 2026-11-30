namespace MMCA.Common.Infrastructure.Persistence.Inbox;

/// <summary>
/// The broker consume currently running on this async flow: which message, and which handler. Set
/// by the integration-event consumers around each handler invocation and read by
/// <see cref="EfInboxRecorder"/>, which stages a row only for the handler and message being consumed.
/// <para>
/// The guard exists because the same handler classes also run outside a broker consume: the
/// in-process <c>DomainEventDispatcher</c> delivers an integration event raised as a domain event to
/// its <c>IIntegrationEventHandler</c>s, and a handler can raise further events whose handlers run
/// nested inside it. A row staged there would record a message id no broker delivery ever checks,
/// or, for a nested event, a different message under this one's consumer. Matching both the message
/// id and the consumer name keeps staging to exactly the delivery the inbox is deduplicating.
/// </para>
/// </summary>
internal static class InboxConsumeScope
{
    private static readonly AsyncLocal<Entry?> CurrentEntry = new();

    /// <summary>Gets the consume in progress on this async flow, or <see langword="null"/> outside one.</summary>
    internal static Entry? Current => CurrentEntry.Value;

    /// <summary>
    /// Marks <paramref name="consumer"/> as handling <paramref name="messageId"/> until the returned
    /// handle is disposed, which restores whatever was current before (a nested consume never leaks
    /// its marker into the outer one).
    /// </summary>
    /// <param name="messageId">The broker message id being consumed.</param>
    /// <param name="consumer">The inbox consumer name of the handler about to run.</param>
    /// <returns>The handle that ends the marker.</returns>
    internal static Handle Enter(Guid messageId, string consumer)
    {
        var previous = CurrentEntry.Value;
        CurrentEntry.Value = new Entry(messageId, consumer);
        return new Handle(previous);
    }

    /// <summary>One handler consuming one message.</summary>
    /// <param name="MessageId">The broker message id.</param>
    /// <param name="Consumer">The handler's inbox consumer name.</param>
    internal sealed record Entry(Guid MessageId, string Consumer);

    /// <summary>Restores the previous marker when disposed.</summary>
    internal readonly struct Handle(Entry? previous) : IDisposable
    {
        /// <inheritdoc />
        public void Dispose() => CurrentEntry.Value = previous;
    }
}
