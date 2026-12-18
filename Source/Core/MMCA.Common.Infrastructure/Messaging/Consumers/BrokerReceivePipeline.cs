using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Messaging.Transports;
using MMCA.Common.Shared.Messaging;

namespace MMCA.Common.Infrastructure.Messaging.Consumers;

/// <summary>
/// The framework's one <see cref="IBrokerReceivePipeline"/>, shared by every transport. Per delivered
/// message it restores the publisher's trace context as the parent of a Consumer span, resolves the
/// subscription from <see cref="BrokerHeaders.EventName"/>, deserializes the body, and runs the
/// subscription's consumer (inbox, origin restore, handlers) with in-process exponential retry, each
/// attempt in a FRESH DI scope. When every retry fails it asks the transport for a second-level
/// redelivery on the host's queue, and once those are spent too it dead-letters the message with one
/// Error. A message it refuses before any handler runs (an event this host does not consume, a body
/// that does not deserialize, an event older than the inbox horizon of <c>Inbox:RetentionDays</c>) is
/// dead-lettered with one Warning; the origin signer logs the one it refuses. Every dead letter counts
/// once on <c>broker.fault.count</c>, tagged with its reason.
/// <para>
/// It never throws for a handler or payload failure. The only exception it lets out is the
/// <see cref="OperationCanceledException"/> of the host's own token, and the transport then leaves the
/// message unacknowledged so the broker delivers it again after the restart.
/// </para>
/// </summary>
internal sealed partial class BrokerReceivePipeline : IBrokerReceivePipeline
{
    /// <summary>The dead-letter reason for a delivery whose event name this host does not consume.</summary>
    internal const string UnknownEventReason = "unknown-event";

    /// <summary>The dead-letter reason for a body that does not deserialize to the subscription's type.</summary>
    internal const string PoisonReason = "poison";

    /// <summary>The dead-letter reason for a message whose handlers failed every retry and redelivery.</summary>
    internal const string HandlerFailedReason = "handler-failed";

    /// <summary>
    /// The dead-letter reason for an event older than this host's inbox horizon
    /// (<c>Inbox:RetentionDays</c>): its inbox rows may already be purged, so running its handlers
    /// could repeat work the inbox can no longer prove was done.
    /// </summary>
    internal const string PastInboxHorizonReason = "past-inbox-horizon";

    /// <summary>The dead-letter reason for a message whose origin does not verify while origin signing is enforced.</summary>
    internal const string OriginUnverifiedReason = "origin-unverified";

    /// <summary>
    /// Gets the signer that verifies each message's origin before any handler runs (STRIDE-S-001/T-001).
    /// Set by <c>AddBrokerMessaging</c>; a pipeline constructed without it verifies nothing.
    /// </summary>
    internal OriginSigner? OriginSigner { get; init; }

    /// <summary>The longest dead-letter detail written; brokers cap the description they store.</summary>
    private const int MaxDetailLength = 1024;

    private readonly BrokerTopology _topology;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly MessageBusSettings _settings;
    private readonly TimeSpan[] _redeliveryIntervals;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BrokerReceivePipeline> _logger;
    private readonly Dictionary<string, Type> _consumerTypes;
    private readonly TimeSpan? _inboxHorizon;

    /// <summary>Initializes a new instance of the <see cref="BrokerReceivePipeline"/> class.</summary>
    /// <param name="topology">The host's topology.</param>
    /// <param name="scopeFactory">Creates the fresh scope of each attempt.</param>
    /// <param name="settings">The bound <c>MessageBus</c> section (retry and redelivery policy).</param>
    /// <param name="maxRedeliveryDelay">The selected transport's redelivery delay cap, or <see langword="null"/>.</param>
    /// <param name="timeProvider">The clock retry delays wait on, and the inbox horizon is measured against.</param>
    /// <param name="logger">The pipeline's logger.</param>
    /// <param name="inboxHorizon">
    /// How long this host's inbox keeps its rows (<c>Inbox:RetentionDays</c>), or <see langword="null"/>
    /// when the host has no inbox or keeps its rows forever. An event that occurred longer ago than this
    /// is dead-lettered without running any handler.
    /// </param>
    public BrokerReceivePipeline(
        BrokerTopology topology,
        IServiceScopeFactory scopeFactory,
        MessageBusSettings settings,
        TimeSpan? maxRedeliveryDelay,
        TimeProvider timeProvider,
        ILogger<BrokerReceivePipeline> logger,
        TimeSpan? inboxHorizon)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _topology = topology;
        _scopeFactory = scopeFactory;
        _settings = settings;
        _redeliveryIntervals = BrokerTransportPolicies.BuildRedeliveryIntervals(settings, maxRedeliveryDelay);
        _timeProvider = timeProvider;
        _logger = logger;
        _inboxHorizon = inboxHorizon;
        _consumerTypes = topology.Subscriptions.ToDictionary(
            s => s.EventName,
            BrokerConsumerBuilder.ConsumerTypeFor,
            StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<BrokerDisposition> ProcessAsync(IncomingBrokerMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        using var activity = StartConsumerActivity(message);

        if (!TryResolve(message, out var subscription, out var integrationEvent, out var rejection))
        {
            activity?.SetStatus(ActivityStatusCode.Error, rejection.Reason);
            return rejection;
        }

        activity?.SetTag("mmca.event.name", subscription.EventName);

        // STRIDE-S-001/T-001: before any handler, and before any retry (no retry can make a forged
        // origin genuine). The signer logs and counts; enforced, the message is dead-lettered rather
        // than run as the identity and tenant its headers claim.
        if (IsOriginRejected(message))
        {
            activity?.SetStatus(ActivityStatusCode.Error, OriginUnverifiedReason);
            return DeadLetter(
                subscription,
                OriginUnverifiedReason,
                "The message's origin (user, roles, permissions, tenant) is unsigned or does not verify against this host's MessageBus:OriginSigning keys, and origin signing is enforced.");
        }

        if (IsPastInboxHorizon(integrationEvent, out var age))
        {
            LogPastInboxHorizon(_logger, subscription.EventType.Name, integrationEvent.MessageId, _topology.QueueName, age, _inboxHorizon!.Value);
            activity?.SetStatus(ActivityStatusCode.Error, PastInboxHorizonReason);
            return DeadLetter(
                subscription,
                PastInboxHorizonReason,
                $"The event occurred {age} ago, beyond this host's inbox horizon of {_inboxHorizon.Value} (Inbox:RetentionDays): its inbox rows may be purged, so its handlers were not run.");
        }

        var failure = await ConsumeWithRetryAsync(_consumerTypes[subscription.EventName], integrationEvent, message.Headers, cancellationToken)
            .ConfigureAwait(false);
        if (failure is null)
        {
            return BrokerDisposition.Complete;
        }

        activity?.SetStatus(ActivityStatusCode.Error, failure.Message);
        return AfterRetriesExhausted(message.RedeliveryCount, subscription, integrationEvent, failure);
    }

    /// <summary>Verifies the message's origin signature; true when enforcement refuses it.</summary>
    private bool IsOriginRejected(IncomingBrokerMessage message) =>
        OriginSigner is { } signer
        && signer.Verify(
            OriginEnvelope.ForBroker(message.Headers, message.Body.Span),
            message.Headers.TryGetValue(MessageHeaders.OriginSignature, out var signature) ? signature : null)
            == OriginVerdict.Rejected;

    /// <summary>
    /// Resolves the subscription from the event-name header and deserializes the body. A delivery
    /// that fails either step is rejected with the dead-letter disposition: no retry can fix it.
    /// </summary>
    private bool TryResolve(
        IncomingBrokerMessage message,
        [NotNullWhen(true)] out BrokerSubscription? subscription,
        [NotNullWhen(true)] out IIntegrationEvent? integrationEvent,
        [NotNullWhen(false)] out BrokerDisposition.DeadLetter? rejection)
    {
        integrationEvent = null;

        var eventName = message.EventName;
        if (eventName is null || !_topology.TryGetSubscription(eventName, out subscription))
        {
            subscription = null;
            LogUnknownEvent(_logger, eventName ?? "<missing>", _topology.QueueName, message.BrokerMessageId);
            rejection = DeadLetter(
                subscription: null,
                UnknownEventReason,
                $"The host consuming '{_topology.QueueName}' has no subscription for event '{eventName ?? "<missing " + BrokerHeaders.EventName + " header>"}'.");
            return false;
        }

        try
        {
            integrationEvent = JsonSerializer.Deserialize(message.Body.Span, subscription.EventType, BrokerWire.JsonOptions) as IIntegrationEvent;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            LogPoison(_logger, ex, subscription.EventType.Name, _topology.QueueName, message.BrokerMessageId);
            rejection = DeadLetter(subscription, PoisonReason, Truncate(ex.Message));
            return false;
        }

        if (integrationEvent is null)
        {
            LogPoison(_logger, null, subscription.EventType.Name, _topology.QueueName, message.BrokerMessageId);
            rejection = DeadLetter(subscription, PoisonReason, $"The body is not a {subscription.EventType.Name}.");
            return false;
        }

        rejection = null;
        return true;
    }

    /// <summary>
    /// The disposition once every in-process retry failed: the next second-level redelivery while one
    /// is left, otherwise a dead-letter with one Error log.
    /// </summary>
    private BrokerDisposition AfterRetriesExhausted(
        int redeliveryCount,
        BrokerSubscription subscription,
        IIntegrationEvent integrationEvent,
        Exception failure)
    {
        if (redeliveryCount < _redeliveryIntervals.Length)
        {
            var delay = _redeliveryIntervals[redeliveryCount];
            LogRedelivering(_logger, subscription.EventType.Name, integrationEvent.MessageId, redeliveryCount + 1, _redeliveryIntervals.Length, delay);
            return new BrokerDisposition.Redeliver(delay, redeliveryCount + 1);
        }

        var detail = Describe(failure);
        LogDeadLettered(_logger, failure, subscription.EventType.Name, integrationEvent.MessageId, _topology.QueueName, detail);
        return DeadLetter(subscription, HandlerFailedReason, detail);
    }

    /// <summary>
    /// The one place this pipeline creates a dead-letter disposition, so no reason can be added without
    /// being counted. <paramref name="subscription"/> is null when this host does not consume the event.
    /// </summary>
    private BrokerDisposition.DeadLetter DeadLetter(BrokerSubscription? subscription, string reason, string detail)
    {
        BrokerMetrics.CountDeadLetter(subscription?.EventType.Name, _topology.QueueName, reason);
        return new BrokerDisposition.DeadLetter(reason, detail);
    }

    /// <summary>
    /// Runs the consumer up to <see cref="MessageBusSettings.RetryLimit"/> + 1 times, each attempt in a
    /// fresh scope, waiting <see cref="BrokerTransportPolicies.RetryDelay"/> between attempts.
    /// </summary>
    /// <returns><see langword="null"/> on success; otherwise the last attempt's exception.</returns>
    private async Task<Exception?> ConsumeWithRetryAsync(
        Type consumerType,
        IIntegrationEvent integrationEvent,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        var retryLimit = Math.Max(0, _settings.RetryLimit);
        Exception? failure = null;

        for (var attempt = 0; attempt <= retryLimit; attempt++)
        {
            if (attempt > 0)
            {
                var delay = BrokerTransportPolicies.RetryDelay(_settings, attempt);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await ConsumeOnceAsync(consumerType, integrationEvent, headers, cancellationToken).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // A cancellation of the host's own token is not a failure and propagates (the filter
                // lets it through); anything else, including a handler's own timeout, is retried.
                failure = ex;
                if (attempt < retryLimit)
                {
                    LogAttemptFailed(_logger, ex, integrationEvent.GetType().Name, integrationEvent.MessageId, attempt + 1, retryLimit + 1);
                }
            }
        }

        return failure;
    }

    private async Task ConsumeOnceAsync(
        Type consumerType,
        IIntegrationEvent integrationEvent,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var consumer = (IBrokerMessageConsumer)scope.ServiceProvider.GetRequiredService(consumerType);
            await consumer.ConsumeAsync(integrationEvent, headers, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts the Consumer span, parented on the publisher's W3C context when the message carries one,
    /// so the sampling decision travels with it: an unsampled publisher yields an unsampled consumer
    /// span under a parent-based sampler.
    /// </summary>
    private Activity? StartConsumerActivity(IncomingBrokerMessage message)
    {
        ActivityContext parent = default;
        if (message.Headers.TryGetValue(BrokerHeaders.TraceParent, out var traceParent))
        {
            message.Headers.TryGetValue(BrokerHeaders.TraceState, out var traceState);
            if (!ActivityContext.TryParse(traceParent, traceState, isRemote: true, out parent))
            {
                parent = default;
            }
        }

        var activity = BrokerWire.ActivitySource.StartActivity(_topology.QueueName + " process", ActivityKind.Consumer, parent);
        if (activity is not null)
        {
            activity.SetTag("messaging.system", BrokerWire.MessagingSystem);
            activity.SetTag("messaging.operation.type", "process");
            activity.SetTag("messaging.destination.name", _topology.QueueName);
            if (message.Headers.TryGetValue(BrokerHeaders.MessageId, out var messageId))
            {
                activity.SetTag("messaging.message.id", messageId);
            }
        }

        return activity;
    }

    /// <summary>
    /// Whether <paramref name="integrationEvent"/> occurred longer ago than the inbox keeps its rows.
    /// The inbox purge deletes a row once its <c>ProcessedOn</c> passes the horizon, and a row is
    /// never processed before its event occurred, so an event still inside the horizon always finds
    /// the rows of any earlier delivery; one outside it may not, and would then run its handlers
    /// again. An event with no occurrence stamp (the default value) has no provable age and is let
    /// through.
    /// </summary>
    private bool IsPastInboxHorizon(IIntegrationEvent integrationEvent, out TimeSpan age)
    {
        age = TimeSpan.Zero;
        if (_inboxHorizon is not { } horizon || integrationEvent.DateOccurred == default)
        {
            return false;
        }

        age = _timeProvider.GetUtcNow().UtcDateTime - integrationEvent.DateOccurred;
        return age > horizon;
    }

    /// <summary>Every exception message in the chain, innermost cause included, on one line.</summary>
    private static string Describe(Exception failure)
    {
        List<string> messages = [];
        for (Exception? current = failure; current is not null; current = current.InnerException)
        {
            messages.Add(current.GetType().Name + ": " + current.Message);
        }

        return Truncate(string.Join(" | ", messages));
    }

    private static string Truncate(string value) =>
        value.Length <= MaxDetailLength ? value : value[..MaxDetailLength];

    [LoggerMessage(Level = LogLevel.Warning, Message = "Broker message {BrokerMessageId} on queue {Queue} carries event '{EventName}', which this host does not consume; dead-lettered")]
    private static partial void LogUnknownEvent(ILogger logger, string eventName, string queue, string brokerMessageId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Broker message {BrokerMessageId} on queue {Queue} does not deserialize to {EventType}; dead-lettered as poison")]
    private static partial void LogPoison(ILogger logger, Exception? ex, string eventType, string queue, string brokerMessageId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Integration event {EventType} (message {MessageId}) on queue {Queue} occurred {Age} ago, beyond the inbox horizon of {Horizon} (Inbox:RetentionDays); dead-lettered without running its handlers")]
    private static partial void LogPastInboxHorizon(ILogger logger, string eventType, Guid messageId, string queue, TimeSpan age, TimeSpan horizon);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Integration event {EventType} (message {MessageId}) failed attempt {Attempt} of {Attempts}; retrying in a fresh scope")]
    private static partial void LogAttemptFailed(ILogger logger, Exception ex, string eventType, Guid messageId, int attempt, int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Integration event {EventType} (message {MessageId}) exhausted its in-process retries; scheduling redelivery {Redelivery} of {Redeliveries} in {Delay}")]
    private static partial void LogRedelivering(ILogger logger, string eventType, Guid messageId, int redelivery, int redeliveries, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Error, Message = "Integration event {EventType} (message {MessageId}) exhausted its retries and redeliveries and was dead-lettered from queue {Queue}: {Reasons}")]
    private static partial void LogDeadLettered(ILogger logger, Exception ex, string eventType, Guid messageId, string queue, string reasons);
}
