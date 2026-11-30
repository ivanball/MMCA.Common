namespace MMCA.Common.Infrastructure.Persistence.Inbox;

/// <summary>
/// Default <see cref="IInboxStore"/> used when the inbox is disabled: never dedups and records
/// nothing, so every handler runs on every delivery, exactly as it did before the inbox existed.
/// </summary>
internal sealed class NoOpInboxStore : IInboxStore
{
    public Task<bool> IsProcessedAsync(Guid messageId, string consumer, CancellationToken cancellationToken)
        => Task.FromResult(false);

    public Task RecordAsync(Guid messageId, string eventType, string consumer, CancellationToken cancellationToken)
        => Task.CompletedTask;
}
