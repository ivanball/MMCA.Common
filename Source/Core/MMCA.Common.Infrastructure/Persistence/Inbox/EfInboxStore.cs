using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Persistence.Inbox;

/// <summary>
/// EF-backed <see cref="IInboxStore"/> that records, per handler, which messages this service has
/// processed, in the consumer service's own database (the configured outbox data source), so a
/// redelivered message skips the handlers that already succeeded (ADR-021).
/// <para>
/// This store reads and writes on the CONSUME scope. The atomic half of the design lives elsewhere:
/// a handler built on <c>ScopedIntegrationEventHandlerBase</c> stages its own row in its own scope
/// through <see cref="EfInboxRecorder"/>, and its save commits the row with its writes. By the time
/// <see cref="RecordAsync"/> runs for that handler the row is usually already there, and the store
/// writes nothing. For a handler that never saved (or that writes to another physical source) this
/// store writes the row after the handler returned; a crash between the two redelivers the message
/// to that handler, which is why handlers must be idempotent.
/// </para>
/// <para>
/// Concurrent duplicate deliveries are absorbed by the unique index on
/// (<see cref="InboxMessage.MessageId"/>, <see cref="InboxMessage.Consumer"/>), whichever save hits
/// it: this store re-queries and treats the rejection as already recorded, and a handler's own save
/// surfaces the <see cref="DbUpdateException"/> so its mutations roll back and the broker redelivers
/// into the skip path.
/// </para>
/// </summary>
public sealed partial class EfInboxStore(
    IDbContextFactory dbContextFactory,
    IDataSourceResolver dataSourceResolver,
    IOptions<OutboxSettings> outboxOptions,
    ICurrentUserService currentUserService,
    ILogger<EfInboxStore> logger,
    TimeProvider timeProvider) : IInboxStore
{
    /// <summary>
    /// The consumer value of a row written before the inbox was keyed per handler. Such a row means
    /// every handler of its message already ran, so it answers "processed" for any consumer.
    /// </summary>
    internal const string LegacyConsumer = "";

    /// <inheritdoc />
    /// <remarks>One query over the (MessageId, Consumer) index, whatever the number of handlers.</remarks>
    public async Task<IReadOnlySet<string>> GetProcessedConsumersAsync(Guid messageId, CancellationToken cancellationToken)
    {
        var consumers = await ResolveContext().Set<InboxMessage>()
            .AsNoTracking()
            .Where(m => m.MessageId == messageId)
            .Select(m => m.Consumer)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return consumers.ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads before it writes only when the handler staged its own row during this consume
    /// (<see cref="InboxConsumeScope.HasStaged"/>), the one case where its save may already have committed
    /// it; checking first there avoids a rejected insert (and a provider error log) on every such consume.
    /// Every other handler is recorded with a single insert, and a concurrent duplicate is still absorbed
    /// by the unique-index fallback below.
    /// </remarks>
    public async Task RecordAsync(Guid messageId, string eventType, string consumer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        ArgumentNullException.ThrowIfNull(consumer);

        var context = ResolveContext();

        if (InboxConsumeScope.HasStaged(messageId, consumer)
            && await IsRecordedAsync(context, messageId, consumer, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // EF DbSet.Add is intentionally synchronous (in-memory); AddAsync is only for special value generators (EF guidance).
        var entry = context.Set<InboxMessage>().Add(new InboxMessage
        {
            MessageId = messageId,
            EventType = eventType,
            Consumer = consumer,
            ProcessedOn = timeProvider.GetUtcNow().UtcDateTime,
        });

        try
        {
            // Saved as the consume scope's user: the publisher's origin is restored onto this scope
            // before the inbox is touched, and anything a handler left pending on this scope's
            // context is flushed by this save too and must be stamped with that user rather than as
            // the system.
            await context.SaveChangesAsync(currentUserService.UserId, cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // The context is cached per data source for the whole scope, so the rejected row must be
            // detached: left Added, every later SaveChangesAsync on this scope (the next handler's
            // record included) would re-attempt the failed insert and fail.
            entry.State = EntityState.Detached;

            // Only a concurrent duplicate delivery (the unique index) is idempotent and safe to
            // absorb. Re-query instead of sniffing provider-specific error codes, so the check holds
            // for every engine. Any other write failure must surface: swallowing it would ACK a
            // message whose inbox row was never written, hiding the failure from the redelivery.
            if (!await IsRecordedAsync(context, messageId, consumer, cancellationToken).ConfigureAwait(false))
                throw;

            LogConcurrentDuplicate(logger, messageId, consumer);
        }
    }

    /// <summary>
    /// Whether a row records <paramref name="consumer"/> (or, through a legacy row, every handler)
    /// as having processed <paramref name="messageId"/>. Seeks the (MessageId, Consumer) index. Used after
    /// a staged handler returns and after a rejected insert.
    /// </summary>
    private static Task<bool> IsRecordedAsync(
        ApplicationDbContext context,
        Guid messageId,
        string consumer,
        CancellationToken cancellationToken) =>
        context.Set<InboxMessage>()
            .AsNoTracking()
            .AnyAsync(
                m => m.MessageId == messageId && (m.Consumer == consumer || m.Consumer == LegacyConsumer),
                cancellationToken);

    private ApplicationDbContext ResolveContext()
    {
        var target = dataSourceResolver.ResolveLogical(outboxOptions.Value.DataSource, outboxOptions.Value.DatabaseName);
        return dbContextFactory.GetDbContext(target);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Inbox row for message {MessageId} and consumer {Consumer} already existed (concurrent duplicate delivery), treated as recorded")]
    private static partial void LogConcurrentDuplicate(ILogger logger, Guid messageId, string consumer);
}
