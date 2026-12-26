using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Hosting.Background;

namespace MMCA.Common.Infrastructure.Messaging.Transports.PostgreSql;

/// <summary>
/// The PostgreSQL transport's dead-letter retention sweep: every hour, on one replica of the host (the
/// <see cref="PeriodicBackgroundService.CycleLock"/>), it deletes the host queue's <c>dead_letters</c>
/// rows older than <see cref="PostgreSqlTransportSettings.DeadLetterRetentionDays"/> in batches, oldest
/// first, and records the queue's remaining depth on <see cref="BrokerMetrics.DeadLetterDepthGauge"/>.
/// Without it the table only grows, and nothing reports how many events are waiting for triage.
/// <para>
/// It runs against the broker database (the transport's own data source), over the host's own queue
/// only, so each consuming service owns its dead letters. A retention of zero or less keeps every row
/// and still records the depth. The deletion is logged at Warning with its count, because it destroys
/// the only record that those events failed.
/// </para>
/// </summary>
internal sealed partial class PostgreSqlDeadLetterCleanupService : PeriodicBackgroundService
{
    /// <summary>The most rows one delete statement removes.</summary>
    internal const int BatchSize = 1000;

    private const string TransportTag = "postgresql";

    private readonly IPostgreSqlMessageStore _store;
    private readonly string _queue;
    private readonly int _retentionDays;
    private readonly IDistributedLock? _cycleLock;
    private readonly IBackgroundWorkHold? _workHold;
    private readonly ILogger<PostgreSqlDeadLetterCleanupService> _logger;

    /// <summary>Initializes a new instance of the <see cref="PostgreSqlDeadLetterCleanupService"/> class.</summary>
    /// <param name="store">The message store.</param>
    /// <param name="queue">The host queue whose dead letters this sweep owns.</param>
    /// <param name="retentionDays">The retention in days; zero or less keeps dead letters forever.</param>
    /// <param name="cycleLock">The lock that runs the sweep on one replica per interval, or <see langword="null"/>.</param>
    /// <param name="timeProvider">The clock for the startup delay and the interval.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="workHold">The hold that keeps the sweep from running, or <see langword="null"/>.</param>
    public PostgreSqlDeadLetterCleanupService(
        IPostgreSqlMessageStore store,
        string queue,
        int retentionDays,
        IDistributedLock? cycleLock,
        TimeProvider timeProvider,
        ILogger<PostgreSqlDeadLetterCleanupService> logger,
        IBackgroundWorkHold? workHold = null)
        : base(timeProvider, logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);

        _store = store;
        _queue = queue;
        _retentionDays = retentionDays;
        _cycleLock = cycleLock;
        _workHold = workHold;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromHours(1);

    /// <inheritdoc />
    protected override IDistributedLock? CycleLock => _cycleLock;

    /// <inheritdoc />
    protected override IBackgroundWorkHold? WorkHold => _workHold;

    /// <inheritdoc />
    protected override async Task ExecuteCycleAsync(CancellationToken stoppingToken)
    {
        if (_retentionDays > 0)
        {
            var deleted = await PurgeAsync(TimeSpan.FromDays(_retentionDays), stoppingToken).ConfigureAwait(false);
            if (deleted > 0)
            {
                LogPurged(_logger, deleted, _queue, _retentionDays);
            }
        }

        var depth = await _store.CountDeadLettersAsync(_queue, stoppingToken).ConfigureAwait(false);
        BrokerMetrics.DeadLetterDepthGauge.Record(
            depth,
            new KeyValuePair<string, object?>("transport", TransportTag),
            new KeyValuePair<string, object?>("queue", _queue));
    }

    private async Task<int> PurgeAsync(TimeSpan retention, CancellationToken stoppingToken)
    {
        var total = 0;
        int deleted;
        do
        {
            deleted = await _store.PurgeDeadLettersAsync(_queue, retention, BatchSize, stoppingToken).ConfigureAwait(false);
            total += deleted;
        }
        while (deleted == BatchSize && !stoppingToken.IsCancellationRequested);

        return total;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deleted {Count} PostgreSQL dead letters of queue {Queue} older than {RetentionDays} days")]
    private static partial void LogPurged(ILogger logger, int count, string queue, int retentionDays);
}
