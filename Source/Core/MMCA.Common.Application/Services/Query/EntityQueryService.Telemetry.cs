using System.Diagnostics;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Shared.Abstractions;
using StackExchange.Profiling;

namespace MMCA.Common.Application.Services.Query;

/// <content>
/// What the decorator pipeline does for a query handler, for the reads that reach the service without
/// one (the REST read actions above all): a name on the SQL, a duration and a profiler step.
/// </content>
public partial class EntityQueryService<TEntity, TEntityDTO, TIdentifierType>
{
    /// <summary>
    /// Runs a read under the name <c>read:{Entity}.{Operation}</c>, recording its duration in the
    /// histogram the query handlers use, with their outcomes.
    /// </summary>
    /// <remarks>
    /// A read made inside a handler (a <see cref="QueryTagScope"/> is open) runs as is: the handler's
    /// name is the more useful one, and its own measurement already covers the read. Nothing is logged:
    /// a failed read is logged by the controller, and an exception by the boundary that handles it.
    /// </remarks>
    /// <typeparam name="TResult">The read's result type.</typeparam>
    /// <param name="operation">The operation half of the name.</param>
    /// <param name="read">The read.</param>
    /// <param name="cancellationToken">The caller's token, which tells a cancellation from an exception.</param>
    /// <returns>The read's own result.</returns>
    private static async Task<TResult> MeasureAsync<TResult>(
        string operation,
        Func<Task<TResult>> read,
        CancellationToken cancellationToken)
        where TResult : Result
    {
        if (QueryTagScope.Current is not null)
            return await read().ConfigureAwait(false);

        var name = $"read:{typeof(TEntity).Name}.{operation}";
        var startTimestamp = Stopwatch.GetTimestamp();

        using var step = MiniProfiler.Current?.Step(name);
        using (QueryTagScope.Begin(name))
        {
            try
            {
                var result = await read().ConfigureAwait(false);
                CqrsMetrics.RecordQueryDuration(name, Stopwatch.GetElapsedTime(startTimestamp), result.IsFailure ? "failed" : "completed");
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CqrsMetrics.RecordQueryDuration(name, Stopwatch.GetElapsedTime(startTimestamp), "cancelled");
                throw;
            }
            catch (Exception)
            {
                CqrsMetrics.RecordQueryDuration(name, Stopwatch.GetElapsedTime(startTimestamp), "exception");
                throw;
            }
        }
    }
}
