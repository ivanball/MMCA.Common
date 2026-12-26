using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Retention;

namespace MMCA.Common.Infrastructure.Persistence.Auth;

/// <summary>
/// Background service that hard-deletes spent <see cref="RefreshSession"/> rows: every session that
/// stopped being usable more than <see cref="RefreshSessionSettings.RetentionDays"/> ago.
/// <para>
/// <b>Why hard delete.</b> Sessions are framework bookkeeping, not an aggregate: the row carries no
/// soft-delete flag and no audit stamps, and its whole content is a credential digest plus the IP and
/// user-agent of the device that signed in. Keeping it past its usefulness is a growing table AND a
/// growing set of records describing a data subject's devices (ADR-005), so the sweep removes the row
/// rather than flagging it.
/// </para>
/// <para>
/// <b>Retention bounds reuse detection.</b> BR-206 catches a replayed refresh token by finding its
/// revoked row and revoking the whole family; a rotation chain (<c>ReplacedByTokenHash</c>) older than
/// the window is gone, so a replay of a token that old reads as an unknown token and fails alone
/// instead of signalling reuse. The default window (30 days) is far past the default refresh-token
/// lifetime (7 days), so every token still capable of being replayed still has its row. A host that
/// shortens <c>RefreshSessions:RetentionDays</c> below <c>Jwt:RefreshTokenExpirationDays</c> is
/// choosing to lose that signal.
/// </para>
/// <para>
/// <b>One source, unlike the outbox.</b> Sessions live in exactly one physical source (the outbox
/// lives in all of them), so the sweep resolves that single source the same way
/// <see cref="EFRefreshSessionStore"/> does: the entity registry first, then the source named by
/// <c>RefreshSessions:DataSourceName</c>. A tenant that keeps its own copy of that source has its own
/// table, so the sweep visits the shared database and then each such tenant's, and one it cannot
/// reach does not stop the others. It is registered only when <c>RefreshSessions:Enabled</c>
/// is set, so a host that never mapped the table never starts it.
/// </para>
/// </summary>
/// <param name="scopeFactory">Factory for the DI scope each sweep resolves its context from.</param>
/// <param name="logger">Logger for sweep diagnostics; the per-sweep deleted count is logged here.</param>
/// <param name="options">Bound refresh-session settings (retention window and sweep interval).</param>
/// <param name="timeProvider">
/// Clock for the sweep interval and the retention cutoff; injected so tests can drive the hour-scale
/// loop deterministically.
/// </param>
/// <param name="cycleLock">
/// The lock that runs the sweep on one replica per interval (see
/// <see cref="PeriodicBackgroundService.CycleLock"/>), or <see langword="null"/> to sweep on every replica.
/// </param>
public sealed partial class RefreshSessionCleanupService(
    IServiceScopeFactory scopeFactory,
    ILogger<RefreshSessionCleanupService> logger,
    IOptions<RefreshSessionSettings> options,
    TimeProvider timeProvider,
    IDistributedLock? cycleLock = null)
    : PeriodicBackgroundService(timeProvider, logger)
{
    private readonly RefreshSessionSettings _settings = options.Value;

    // Not the timeProvider parameter itself: the base constructor already receives it, and capturing
    // the same parameter into this type's state would be CS9107.
    private readonly TimeProvider _timeProvider = timeProvider;

    /// <inheritdoc />
    /// <remarks>
    /// The purge is idempotent, so it runs on one replica per interval when the host registers a lock
    /// (<c>AddInfrastructure</c> always does) rather than once per replica.
    /// </remarks>
    protected override IDistributedLock? CycleLock => cycleLock;

    /// <inheritdoc />
    protected override IBackgroundWorkHold? WorkHold => BackgroundWorkGate.FindHold(scopeFactory);

    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromHours(_settings.CleanupIntervalHours);

    /// <summary>
    /// Gets one full interval: the first sweep waits a whole interval so cleanup never competes with
    /// startup or migration work.
    /// </summary>
    protected override TimeSpan StartupDelay => Interval;

    /// <inheritdoc />
    protected override bool IsEnabled
    {
        get
        {
            // Registration is already gated on Enabled; this second check is what keeps a host that
            // registers the service by hand from sweeping a table its model never mapped.
            if (!_settings.Enabled)
            {
                LogSessionsDisabled(logger);
                return false;
            }

            if (_settings.RetentionDays <= 0)
            {
                LogCleanupDisabled(logger);
                return false;
            }

            return true;
        }
    }

    /// <inheritdoc />
    protected override Task ExecuteCycleAsync(CancellationToken stoppingToken) => PurgeAsync(stoppingToken);

    /// <inheritdoc />
    protected override void LogCycleFailure(Exception exception) => LogCleanupError(logger, exception);

    /// <summary>
    /// Deletes every session that died before the cutoff. "Died" is the revocation instant when the
    /// row was revoked and the expiry instant when it aged out un-revoked, so a live session is never
    /// a candidate however old it is, and a session revoked minutes ago survives even if it expired
    /// long before (that recent revocation is exactly what reuse detection reads).
    /// </summary>
    internal async Task PurgeAsync(CancellationToken cancellationToken)
    {
        var cutoff = _timeProvider.GetUtcNow().UtcDateTime.Subtract(TimeSpan.FromDays(_settings.RetentionDays));

        foreach (var target in GetTargets())
        {
            var sourceName = target.ToString();
            try
            {
                await PurgeTargetAsync(target, sourceName, cutoff, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // One unreachable database must not stop the others from being purged
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogSourcePurgeError(logger, sourceName, ex);
            }
        }
    }

    /// <summary>The databases holding the table: the shared one, then each tenant's own copy.</summary>
    private List<TenantDataSourceTarget> GetTargets()
    {
        using var scope = scopeFactory.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<IEntityDataSourceRegistry>();
        var resolver = scope.ServiceProvider.GetRequiredService<IDataSourceResolver>();
        return TenantDataSourceTargets.ExpandHome(scope.ServiceProvider, ResolveDataSourceKey(registry, resolver));
    }

    private async Task PurgeTargetAsync(
        TenantDataSourceTarget target,
        string sourceName,
        DateTime cutoff,
        CancellationToken cancellationToken)
    {
        // The tenant is set before the context is asked for (see CreateTenantScope).
        using var scope = scopeFactory.CreateTenantScope(target);
        var context = scope.ServiceProvider.GetRequiredService<IDbContextFactory>().GetDbContext(target.Source);

        // The source can be reachable and still not map the table (a host that pointed
        // RefreshSessions:DataSourceName at the wrong database). Say so once per sweep rather than
        // failing with a translation error the operator has to decode.
        if (context.Model.FindEntityType(typeof(RefreshSession)) is null)
        {
            LogTableNotMapped(logger, _settings.DataSourceName);
            return;
        }

        // Each leg of the predicate has its own index (ExpiresAtIndexName, RevokedAtIndexName), so a
        // batch seeks the dead rows instead of scanning the table; ordered by the key for a stable
        // batch boundary. Logged on every sweep, zero included: this line is the operator's evidence that retention
        // is running at all, which a "only when it deleted something" log cannot give.
        await BatchedDelete.DeleteAsync<RefreshSession, Guid>(
            context,
            s => s.RevokedAt != null && s.RevokedAt < cutoff
                || s.RevokedAt == null && s.ExpiresAt < cutoff,
            s => s.Id,
            deleted => LogPurged(logger, deleted, _settings.RetentionDays, sourceName),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves the one physical source holding the table, matching
    /// <see cref="EFRefreshSessionStore"/> exactly so the sweep can never visit a different database
    /// than the store reads.
    /// </summary>
    private DataSourceKey ResolveDataSourceKey(IEntityDataSourceRegistry registry, IDataSourceResolver resolver) =>
        FrameworkTableTargets.ResolveHome<RefreshSession>(registry, resolver, _settings.DataSourceName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refresh-session cleanup not started: RefreshSessions:Enabled is false")]
    private static partial void LogSessionsDisabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refresh-session cleanup disabled: RefreshSessions:RetentionDays is 0")]
    private static partial void LogCleanupDisabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Purged {Count} refresh sessions that stopped being usable more than {RetentionDays} days ago from {DataSourceName}")]
    private static partial void LogPurged(ILogger logger, int count, int retentionDays, string dataSourceName);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refresh-session cleanup found no RefreshSessions table on data source {DataSourceName}; check RefreshSessions:DataSourceName")]
    private static partial void LogTableNotMapped(ILogger logger, string dataSourceName);

    [LoggerMessage(Level = LogLevel.Error, Message = "Refresh-session cleanup failed for data source {DataSourceName}")]
    private static partial void LogSourcePurgeError(ILogger logger, string dataSourceName, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Refresh-session cleanup encountered an error")]
    private static partial void LogCleanupError(ILogger logger, Exception exception);
}
