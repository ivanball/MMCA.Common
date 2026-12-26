using System.Data.Common;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Persistence.Outbox.Administration;

/// <content>Visiting one target, and waking the processor for the rows a visit reset.</content>
public sealed partial class OutboxAdministration
{
    /// <summary>
    /// Runs <paramref name="work"/> against one target in its own scope, setting the tenant BEFORE
    /// the context is asked for (the tenant is what routes the scoped factory to that tenant's
    /// database, and it is also what the query filter reads).
    /// </summary>
    /// <returns>
    /// The work's value, or an <see cref="ErrorType.Unavailable"/> failure naming the target when its
    /// database does not answer: a provider error, or the retrying execution strategy giving up on
    /// one. Cancellation and every other exception propagate.
    /// </returns>
    private async Task<Result<T>> VisitAsync<T>(
        TenantDataSourceTarget target,
        Func<ApplicationDbContext, Task<T>> work,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var scope = scopeFactory.CreateTenantScope(target);

        var dbContextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory>();
        try
        {
            return Result.Success(await work(dbContextFactory.GetDbContext(target.Source)).ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is DbException or RetryLimitExceededException)
        {
            // A provider may report a canceled command as its own exception type.
            cancellationToken.ThrowIfCancellationRequested();

            var sourceName = target.ToString();
            LogSourceUnavailable(logger, sourceName, exception);
            return Result.Failure<T>(Error.Unavailable(
                "Outbox.DataSourceUnavailable",
                $"The outbox data source '{sourceName}' cannot be reached.",
                target: sourceName));
        }
    }

    /// <summary>
    /// Wakes the processor for the rows already reset, rather than leaving them to the next polling
    /// interval, which deployed environments set as high as 300s. Called before a failure is returned
    /// too: the rows reset on the sources visited earlier stay reset.
    /// </summary>
    /// <param name="count">The rows reset so far.</param>
    private void SignalWhenReset(int count)
    {
        if (count > 0)
        {
            outboxSignal.Signal();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The outbox data source {DataSourceName} could not be reached for an operator request")]
    private static partial void LogSourceUnavailable(ILogger logger, string dataSourceName, Exception exception);
}
