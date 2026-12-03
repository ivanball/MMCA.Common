using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// Decorator that invalidates cached data after a command succeeds, when the command
/// implements the <see cref="ICacheInvalidating"/> marker interface. Cache entries
/// matching the command's <see cref="ICacheInvalidating.CachePrefix"/> are evicted; an empty or
/// whitespace prefix is the opt-out and evicts nothing.
/// <para>
/// Invalidation is intentionally skipped on failure results to avoid evicting valid
/// cache entries when the mutation did not actually persist any changes.
/// </para>
/// <para>
/// A handler that THROWS still gets the eviction (and its delayed follow-up), and the exception is
/// then rethrown unchanged. A throw can come after the write committed: a post-save hook such as
/// <c>OnMutatedAsync</c> or <c>OnCreatedAsync</c> runs after the save of a command that is not
/// <c>ITransactional</c>, so skipping the eviction there would leave entries stale until their TTL.
/// When the throw instead rolled the write back, the eviction costs one cache miss.
/// </para>
/// <para>
/// Invalidation is best-effort and deliberately non-cancellable. The command may already have
/// committed by the time it runs, so it uses <see cref="CancellationToken.None"/> rather than the
/// request token (a client disconnect must not abandon the cleanup and strand stale entries). A cache
/// failure is logged at warning level and swallowed rather than propagated, so a cache outage never
/// turns a committed command into a failure, and the delayed follow-up retries it. The one exception
/// is an <see cref="ArgumentException"/>, a prefix the cache rejects (it must end at a ':' boundary):
/// that is a bug in the command, so it is logged at error level, swallowed, and neither retried nor
/// followed up. Entries left behind expire on their own TTL.
/// </para>
/// <para>
/// Under multi-tenancy the prefix is scoped to the resolved tenant (<c>t:{tenantId}:</c>) by the
/// same transformation <see cref="CachingQueryDecorator{TQuery, TResult}"/> applies to its keys, so
/// an invalidation evicts exactly the entries this tenant's queries wrote and can never evict
/// another tenant's cache. With no tenant resolved the prefix is untouched.
/// </para>
/// </summary>
/// <typeparam name="TCommand">The command type.</typeparam>
/// <typeparam name="TResult">The result type returned by the handler.</typeparam>
public sealed partial class CachingCommandDecorator<TCommand, TResult>(
    ICommandHandler<TCommand, TResult> inner,
    ICacheService cacheService,
    ILogger<CachingCommandDecorator<TCommand, TResult>> logger,
    ITenantContext? tenantContext = null) : ICommandHandler<TCommand, TResult>
{
    /// <summary>
    /// Gets or sets the delay before the second, best-effort eviction. A query that missed the cache
    /// and started executing before this command committed can finish afterwards and re-populate the
    /// entry with pre-write state; the delayed re-eviction removes that repopulated entry. Settable so
    /// a test does not have to wait out the production delay.
    /// </summary>
    internal TimeSpan ReInvalidationDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the most recent delayed re-invalidation. Exposed so the fire-and-forget task is observed
    /// rather than dropped, and so a test can await it deterministically.
    /// </summary>
    internal Task InvalidationFollowUp { get; private set; } = Task.CompletedTask;

    /// <inheritdoc />
    public async Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        TResult result;
        try
        {
            result = await inner.HandleAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The handler threw, but the write may already have committed (a post-save hook threw
            // on a command that is not ITransactional), so evict anyway, then rethrow unchanged.
            // After a rollback the eviction only costs a cache miss.
            await InvalidateAsync(command).ConfigureAwait(false);
            throw;
        }

        // Only invalidate cache on success: a failure result persisted nothing, so it must not
        // evict valid cache entries.
        if (!IsFailure(result))
        {
            await InvalidateAsync(command).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Evicts the command's cache prefix and schedules the delayed follow-up, when the command is
    /// <see cref="ICacheInvalidating"/> with a non-empty prefix. Never throws.
    /// </summary>
    private async Task InvalidateAsync(TCommand command)
    {
        // An empty prefix is the opt-out for commands that carry a defaulted prefix, and the guard
        // is load-bearing either way: RemoveByPrefixAsync("") would evict the entire cache.
        if (command is not ICacheInvalidating cacheInvalidating
            || string.IsNullOrWhiteSpace(cacheInvalidating.CachePrefix))
        {
            return;
        }

        // Scoped to the tenant the command ran as, exactly as the query decorator scoped the
        // keys it wrote.
        var cachePrefix = TenantCacheKey.Scope(tenantContext, cacheInvalidating.CachePrefix);

        try
        {
            // CancellationToken.None, not the request token: the command may have committed, so
            // the cleanup must outlive a caller that has already walked away.
            await cacheService.RemoveByPrefixAsync(cachePrefix, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            // The prefix breaks the RemoveByPrefixAsync contract (it must end at a ':'
            // boundary): a bug in the command, not a transient fault, so it is logged at Error
            // and not retried, since the delayed attempt would fail identically.
            LogMisconfiguredCachePrefix(logger, cachePrefix, typeof(TCommand).Name, ex);
            return;
        }
#pragma warning disable CA1031 // Do not catch general exception types: invalidation is best-effort and must never fail a committed command
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCacheInvalidationFailed(logger, cachePrefix, typeof(TCommand).Name, ex);
        }

        // A read that missed the cache before this command committed can still be running its
        // handler against pre-write state and populate the entry after the eviction above.
        // A second, delayed eviction removes that repopulated entry. Scheduled even when the
        // first eviction failed, so a transient failure gets its retry. Best-effort like the
        // first one: ICacheService is a singleton, so the follow-up outlives the request scope
        // safely, and anything it cannot evict expires on its own TTL.
        InvalidationFollowUp = ReInvalidateAfterDelayAsync(cachePrefix);
    }

    /// <summary>
    /// Waits <see cref="ReInvalidationDelay"/> and evicts the prefix a second time, swallowing every
    /// failure exactly like the first eviction does.
    /// </summary>
    private async Task ReInvalidateAfterDelayAsync(string cachePrefix)
    {
        try
        {
            await Task.Delay(ReInvalidationDelay, CancellationToken.None).ConfigureAwait(false);
            await cacheService.RemoveByPrefixAsync(cachePrefix, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Do not catch general exception types: re-invalidation is best-effort and runs detached from the request
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCacheInvalidationFailed(logger, cachePrefix, typeof(TCommand).Name, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Cache invalidation failed for prefix '{CachePrefix}' after command '{CommandName}' committed; stale entries expire on their own TTL")]
    private static partial void LogCacheInvalidationFailed(
        ILogger logger,
        string cachePrefix,
        string commandName,
        Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Command '{CommandName}' declares cache prefix '{CachePrefix}', which the cache rejects (an invalidation prefix must end at a ':' boundary); nothing was invalidated, so its cached entries stay stale until their TTL. Fix the command's CachePrefix")]
    private static partial void LogMisconfiguredCachePrefix(
        ILogger logger,
        string cachePrefix,
        string commandName,
        Exception exception);

    /// <summary>
    /// Checks whether the result is a <see cref="Shared.Abstractions.Result"/> in a failure state.
    /// Uses pattern matching because <typeparamref name="TResult"/> is not constrained to Result.
    /// </summary>
    private static bool IsFailure(TResult result) =>
        result is Shared.Abstractions.Result { IsFailure: true };
}
