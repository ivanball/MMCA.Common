using System.Diagnostics;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Shared.Conventions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// Decorator that logs query execution with correlation ID, duration, and success/failure
/// status. Adds a structured logging scope for consistent trace context.
/// </summary>
/// <typeparam name="TQuery">The query type.</typeparam>
/// <typeparam name="TResult">The result type returned by the handler.</typeparam>
public sealed partial class LoggingQueryDecorator<TQuery, TResult>(
    IQueryHandler<TQuery, TResult> inner,
    ICorrelationContext correlationContext,
    ILogger<LoggingQueryDecorator<TQuery, TResult>> logger) : IQueryHandler<TQuery, TResult>
{
    /// <inheritdoc />
    public async Task<TResult> HandleAsync(TQuery query, CancellationToken cancellationToken = default)
    {
        var queryName = typeof(TQuery).Name;
        var correlationId = correlationContext.CorrelationId;

        // The same name the log scope carries is published as the ambient query tag, so the SQL the
        // handler generates several awaits below names this use case in a query store. The query
        // type, not inner.GetType(): "inner" is the next decorator in the chain, never the handler.
        using (QueryTagScope.Begin(queryName))
        using (BeginQueryScope(logger, queryName, ModuleName, correlationId))
        {
            // Timestamp rather than a Stopwatch instance: same resolution, one fewer allocation per
            // query. Elapsed is captured before logging, so the recorded duration excludes the
            // logging itself.
            var startTimestamp = Stopwatch.GetTimestamp();
            try
            {
                var result = await inner.HandleAsync(query, cancellationToken).ConfigureAwait(false);
                var elapsed = Stopwatch.GetElapsedTime(startTimestamp);

                if (result is Shared.Abstractions.Result { IsFailure: true } failureResult)
                {
                    var errorSummary = string.Join("; ", failureResult.Errors.Select(e => $"{e.Code}: {e.Message}"));
                    LogQueryFailed(logger, queryName, (long)elapsed.TotalMilliseconds, correlationId, errorSummary);
                    RecordDuration(queryName, elapsed, "failed");
                }
                else
                {
                    LogQueryCompleted(logger, queryName, (long)elapsed.TotalMilliseconds, correlationId);
                    RecordDuration(queryName, elapsed, "completed");
                }

                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller cancelled (a client disconnect, a host shutdown): not a failure of the
                // query, so it is recorded under its own outcome and logged at Debug rather than
                // inflating the exception outcome. A timeout budget's own expiry is not the caller's
                // token, so it still falls through to the exception branch below.
                var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
                LogQueryCancelled(logger, queryName, (long)elapsed.TotalMilliseconds, correlationId);
                RecordDuration(queryName, elapsed, "cancelled");
                throw;
            }
            catch (Exception ex)
            {
                var elapsed = Stopwatch.GetElapsedTime(startTimestamp);

                // The outcome line only, WITHOUT the exception object, exactly as the command
                // decorator does: the exception is rethrown untouched and the boundary that finally
                // handles it logs it once at Error with its full stack. See LogQueryException.
                LogQueryException(
                    logger,
                    queryName,
                    (long)elapsed.TotalMilliseconds,
                    correlationId,
                    ex.GetType().Name);
                RecordDuration(queryName, elapsed, "exception");
                throw;
            }
        }
    }

    /// <summary>
    /// Source-generated scope, matching <c>LoggingCommandDecorator</c>: avoids the per-query
    /// dictionary allocation and boxing of a <c>BeginScope(new Dictionary&lt;string, object&gt;)</c>
    /// payload while keeping the same structured keys.
    /// </summary>
    private static readonly Func<ILogger, string, string, string, IDisposable?> BeginQueryScope =
        LoggerMessage.DefineScope<string, string, string>(
            "Query {QueryName} [Module: {ModuleName}] [CorrelationId: {CorrelationId}]");

    /// <summary>
    /// Owning module of the query, derived once per closed generic type (the static field is per
    /// <c>TQuery</c>), so every log line a handler emits can be filtered by module without paying
    /// for the namespace parse per execution.
    /// </summary>
    private static readonly string ModuleName = ModuleNameConventions.GetModuleName(typeof(TQuery)) ?? "unknown";

    private static void RecordDuration(string queryName, TimeSpan elapsed, string outcome) =>
        CqrsMetrics.QueryDuration.Record(
            elapsed.TotalMilliseconds,
            new KeyValuePair<string, object?>("query", queryName),
            new KeyValuePair<string, object?>("outcome", outcome));

    [LoggerMessage(Level = LogLevel.Debug, Message = "Query {QueryName} completed in {ElapsedMs}ms [CorrelationId: {CorrelationId}]")]
    private static partial void LogQueryCompleted(ILogger logger, string queryName, long elapsedMs, string correlationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Query {QueryName} failed after {ElapsedMs}ms [CorrelationId: {CorrelationId}]: {ErrorSummary}")]
    private static partial void LogQueryFailed(ILogger logger, string queryName, long elapsedMs, string correlationId, string errorSummary);

    // Warning, and without the exception object: the boundary owns the single Error row and the
    // single stack (ADR-014). This line is the pipeline's own outcome record, and it carries the
    // correlation id the boundary's row carries too, so the two join.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Query {QueryName} threw {ExceptionType} after {ElapsedMs}ms [CorrelationId: {CorrelationId}]; the exception propagates to the boundary, which logs it with its stack")]
    private static partial void LogQueryException(ILogger logger, string queryName, long elapsedMs, string correlationId, string exceptionType);

    // Debug: a caller that walked away is routine traffic, not an outcome an operator acts on.
    [LoggerMessage(Level = LogLevel.Debug, Message = "Query {QueryName} cancelled by the caller after {ElapsedMs}ms [CorrelationId: {CorrelationId}]")]
    private static partial void LogQueryCancelled(ILogger logger, string queryName, long elapsedMs, string correlationId);
}
