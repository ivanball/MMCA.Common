namespace MMCA.Common.Infrastructure.Persistence.Inbox;

/// <summary>
/// Default <see cref="IInboxStore"/> used when the inbox is disabled: never dedups and records
/// nothing, so every handler runs on every delivery, exactly as it did before the inbox existed.
/// </summary>
internal sealed class NoOpInboxStore : IInboxStore
{
    private static readonly Task<IReadOnlySet<string>> Nothing =
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));

    public Task<IReadOnlySet<string>> GetProcessedConsumersAsync(Guid messageId, CancellationToken cancellationToken)
        => Nothing;

    public Task RecordAsync(Guid messageId, string eventType, string consumer, CancellationToken cancellationToken)
        => Task.CompletedTask;
}
