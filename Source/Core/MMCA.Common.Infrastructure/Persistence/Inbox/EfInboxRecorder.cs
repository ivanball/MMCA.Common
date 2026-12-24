using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Persistence.Inbox;

/// <summary>
/// EF-backed <see cref="IInboxRecorder"/>: adds the handler's inbox row to the CURRENT scope's
/// context for the inbox data source, unsaved. Registered scoped, and only when the inbox is enabled.
/// <para>
/// It is resolved from the scope <c>ScopedIntegrationEventHandlerBase</c> opens per delivery, so the
/// context it stages into is the one the handler's own repositories and unit of work resolve from
/// that scope: the handler's <c>SaveChangesAsync</c> commits the row in the same transaction as its
/// writes, a rollback discards it with them, and a scope that never saves discards it on disposal.
/// Atomicity holds when the handler writes to the SAME physical source the inbox lives in (the
/// <c>Outbox:DataSource</c>/<c>Outbox:DatabaseName</c> pair: the single database of a monolith and of
/// a service that owns one). A handler that writes elsewhere has one transaction per source, and the
/// context holding this row is saved and committed last
/// (<see cref="DbContexts.Factory.ScopedContextSet.SnapshotInWriteOrder"/>, which also states what the
/// order cannot cover): a crash in between leaves the message unmarked and it is delivered again.
/// </para>
/// <para>
/// Staging happens only for the handler and message the broker consumer is running right now
/// (<see cref="InboxConsumeScope"/>), never on the in-process dispatch path.
/// </para>
/// </summary>
internal sealed class EfInboxRecorder(
    IDbContextFactory dbContextFactory,
    IDataSourceResolver dataSourceResolver,
    IOptions<OutboxSettings> outboxOptions,
    TimeProvider timeProvider) : IInboxRecorder
{
    /// <inheritdoc />
    public void Stage(Guid messageId, string eventType, string consumer)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        ArgumentNullException.ThrowIfNull(consumer);

        if (InboxConsumeScope.Current is not { } current || !current.Matches(messageId, consumer))
        {
            return;
        }

        // Tells the consumer's RecordAsync that this handler's save may already have committed the
        // row, so it reads before it writes; a handler that never stages is recorded with one insert.
        current.MarkStaged();
        var context = ResolveContext();

        // EF DbSet.Add is intentionally synchronous (in-memory); AddAsync is only for special value generators (EF guidance).
        context.Set<InboxMessage>().Add(new InboxMessage
        {
            MessageId = messageId,
            EventType = eventType,
            Consumer = consumer,
            ProcessedOn = timeProvider.GetUtcNow().UtcDateTime,
        });
    }

    /// <inheritdoc />
    /// <remarks>
    /// A set-based delete issued straight to the database, not a tracked removal: this instance is
    /// resolved from a scope opened for the revoke alone, so its context is fresh and holds nothing
    /// of the failed handler's (a rejected insert, an aborted transaction, a half-cleared tracker).
    /// Only the handler's own row is removed, never a legacy message-wide row.
    /// </remarks>
    public async Task RevokeAsync(Guid messageId, string consumer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consumer);

        if (!IsCurrentConsume(messageId, consumer))
        {
            return;
        }

        await ResolveContext().Set<InboxMessage>()
            .Where(m => m.MessageId == messageId && m.Consumer == consumer)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Whether the broker consumer is running exactly this handler for exactly this message.</summary>
    private static bool IsCurrentConsume(Guid messageId, string consumer) =>
        InboxConsumeScope.Current is { } current && current.Matches(messageId, consumer);

    private DbContexts.ApplicationDbContext ResolveContext()
    {
        var target = dataSourceResolver.ResolveLogical(outboxOptions.Value.DataSource, outboxOptions.Value.DatabaseName);
        return dbContextFactory.GetDbContext(target);
    }
}
