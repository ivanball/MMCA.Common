using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.ViewAs;

namespace MMCA.Common.Infrastructure.Persistence.AuditTrail;

/// <summary>
/// Deletes the view-as grants older than <see cref="ViewAsSettings.RetentionDays"/> (ADR-137), as one
/// step of <see cref="AuditTrailCleanupJob"/>.
/// </summary>
/// <param name="grants">The grant store; it deletes nothing on a host that does not hold the table.</param>
/// <param name="options">Bound view-as settings (the retention window).</param>
/// <param name="timeProvider">Clock abstraction for the retention cutoff.</param>
/// <param name="logger">Logger for sweep diagnostics.</param>
internal sealed partial class ViewAsGrantRetention(
    IViewAsGrantStore grants,
    IOptions<ViewAsSettings> options,
    TimeProvider timeProvider,
    ILogger<ViewAsGrantRetention> logger)
{
    /// <summary>Deletes every grant whose view started before the retention window.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the grants are deleted.</returns>
    public async Task PurgeAsync(CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().UtcDateTime.AddDays(-options.Value.RetentionDays);
        var deleted = await grants.DeleteIssuedBeforeAsync(cutoff, cancellationToken).ConfigureAwait(false);
        if (deleted > 0)
        {
            LogPurged(logger, deleted);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Purged {Count} view-as grants older than ViewAs:RetentionDays")]
    private static partial void LogPurged(ILogger logger, int count);
}
