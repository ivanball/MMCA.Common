namespace MMCA.Common.Infrastructure.Messaging.Broker;

/// <summary>
/// What a transport must do with a delivered message, as decided by <see cref="IBrokerReceivePipeline"/>.
/// A transport applies it; retry counts, intervals and dead-letter policy live once, in the pipeline. The
/// one exception is the PostgreSQL receiver's delivery limit (a row claimed too often without a decision).
/// </summary>
public abstract record BrokerDisposition
{
    /// <summary>Gets the shared <see cref="Completed"/> instance.</summary>
    public static BrokerDisposition Complete { get; } = new Completed();

    /// <summary>The message was handled (or deliberately skipped as a duplicate): acknowledge and remove it.</summary>
    public sealed record Completed : BrokerDisposition;

    /// <summary>
    /// Handling failed and a second-level redelivery is due: enqueue a copy of the message on the host's
    /// queue to become visible after <paramref name="Delay"/>, with <see cref="BrokerHeaders.RedeliveryCount"/>
    /// set to <paramref name="RedeliveryCount"/> and every other header and the body unchanged, then
    /// acknowledge the original.
    /// </summary>
    /// <param name="Delay">How long until the copy may be delivered.</param>
    /// <param name="RedeliveryCount">The value the copy's redelivery-count header carries.</param>
    public sealed record Redeliver(TimeSpan Delay, int RedeliveryCount) : BrokerDisposition;

    /// <summary>
    /// The message cannot be handled (poison, unknown event, an event past the host's inbox horizon, every
    /// retry and redelivery failed, or, on the PostgreSQL transport, a row claimed too many times without
    /// a decision): move it
    /// to the queue's dead-letter location with <paramref name="Reason"/> and <paramref name="Detail"/>
    /// attached where the broker allows, then acknowledge it.
    /// </summary>
    /// <param name="Reason">A short machine-friendly reason, e.g. <c>handler-failed</c>, <c>unknown-event</c>, <c>poison</c>.</param>
    /// <param name="Detail">A human-readable description (exception messages), or <see langword="null"/>.</param>
    public sealed record DeadLetter(string Reason, string? Detail) : BrokerDisposition;
}
