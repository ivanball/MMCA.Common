using System.Diagnostics;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Shared.Conventions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// Decorator that logs command execution with correlation ID, duration, and success/failure
/// status. It sits inside the view-as, feature-gate and authorization decorators, so it logs only
/// commands that passed them. Adds a structured logging scope so that all log
/// entries emitted by inner decorators and the handler share the same correlation context.
/// </summary>
/// <typeparam name="TCommand">The command type.</typeparam>
/// <typeparam name="TResult">The result type returned by the handler.</typeparam>
public sealed partial class LoggingCommandDecorator<TCommand, TResult>(
    ICommandHandler<TCommand, TResult> inner,
    ICorrelationContext correlationContext,
    ILogger<LoggingCommandDecorator<TCommand, TResult>> logger) : ICommandHandler<TCommand, TResult>
{
    /// <inheritdoc />
    public async Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        var commandName = typeof(TCommand).Name;
        var correlationId = correlationContext.CorrelationId;

        // The same name the log scope carries is published as the ambient query tag, so the SQL the
        // handler generates several awaits below names this use case in a query store. The command
        // type, not inner.GetType(): "inner" is the next decorator in the chain, never the handler.
        using (QueryTagScope.Begin(commandName))
        using (BeginCommandScope(logger, commandName, ModuleName, correlationId))
        {
            LogCommandStarted(logger, commandName, correlationId);

            // Timestamp rather than a Stopwatch instance: same resolution, one fewer allocation per
            // command. Elapsed is captured before logging, so the recorded duration excludes the
            // logging itself.
            var startTimestamp = Stopwatch.GetTimestamp();
            try
            {
                var result = await inner.HandleAsync(command, cancellationToken).ConfigureAwait(false);
                var elapsed = Stopwatch.GetElapsedTime(startTimestamp);

                if (result is Shared.Abstractions.Result { IsFailure: true } failureResult)
                {
                    var errorSummary = string.Join("; ", failureResult.Errors.Select(e => $"{e.Code}: {e.Message}"));
                    LogCommandFailed(logger, commandName, (long)elapsed.TotalMilliseconds, correlationId, errorSummary);
                    RecordDuration(commandName, elapsed, "failed");
                }
                else
                {
                    LogCommandCompleted(logger, commandName, (long)elapsed.TotalMilliseconds, correlationId);
                    RecordDuration(commandName, elapsed, "completed");
                }

                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller cancelled (a client disconnect, a host shutdown): not a failure of the
                // command, so it is recorded under its own outcome and logged at Debug rather than
                // inflating the exception outcome. A timeout budget's own expiry is not the caller's
                // token, so it still falls through to the exception branch below.
                var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
                LogCommandCancelled(logger, commandName, (long)elapsed.TotalMilliseconds, correlationId);
                RecordDuration(commandName, elapsed, "cancelled");
                throw;
            }
            catch (Exception ex)
            {
                var elapsed = Stopwatch.GetElapsedTime(startTimestamp);

                // The outcome line only, WITHOUT the exception object: the exception is rethrown
                // untouched and the boundary that finally handles it (GlobalExceptionHandler, or the
                // internal-command processor for a deferred command) logs it once at Error with its
                // full stack. Logging it here too would produce two Error rows and two stacks for every
                // unhandled exception, doubling the ingestion cost of the noisiest events in the
                // system and making an operator counting Errors count each failure twice. The
                // correlation id is what joins this line to that stack.
                LogCommandException(
                    logger,
                    commandName,
                    (long)elapsed.TotalMilliseconds,
                    correlationId,
                    ex.GetType().Name);
                RecordDuration(commandName, elapsed, "exception");
                throw;
            }
        }
    }

    /// <summary>
    /// Source-generated scope: avoids the per-command dictionary/boxing allocation of an
    /// anonymous <c>BeginScope</c> payload while keeping the same structured keys.
    /// </summary>
    private static readonly Func<ILogger, string, string, string, IDisposable?> BeginCommandScope =
        LoggerMessage.DefineScope<string, string, string>(
            "Command {CommandName} [Module: {ModuleName}] [CorrelationId: {CorrelationId}]");

    /// <summary>
    /// Owning module of the command, derived once per closed generic type (the static field is
    /// per <c>TCommand</c>), so every log line a handler emits can be filtered by module without
    /// paying for the namespace parse per execution.
    /// </summary>
    private static readonly string ModuleName = ModuleNameConventions.GetModuleName(typeof(TCommand)) ?? "unknown";

    private static void RecordDuration(string commandName, TimeSpan elapsed, string outcome) =>
        CqrsMetrics.CommandDuration.Record(
            elapsed.TotalMilliseconds,
            new KeyValuePair<string, object?>("command", commandName),
            new KeyValuePair<string, object?>("outcome", outcome));

    // Started is Debug: the completion line already carries the name and duration, and two
    // Information rows per command doubles ingestion cost for no diagnostic gain.
    [LoggerMessage(Level = LogLevel.Debug, Message = "Executing command {CommandName} [CorrelationId: {CorrelationId}]")]
    private static partial void LogCommandStarted(ILogger logger, string commandName, string correlationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Command {CommandName} completed in {ElapsedMs}ms [CorrelationId: {CorrelationId}]")]
    private static partial void LogCommandCompleted(ILogger logger, string commandName, long elapsedMs, string correlationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Command {CommandName} failed after {ElapsedMs}ms [CorrelationId: {CorrelationId}] — {ErrorSummary}")]
    private static partial void LogCommandFailed(ILogger logger, string commandName, long elapsedMs, string correlationId, string errorSummary);

    // Warning, and without the exception object: the boundary owns the single Error row and the
    // single stack (ADR-014). This line is the pipeline's own outcome record, and it carries the
    // correlation id the boundary's row carries too, so the two join.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Command {CommandName} threw {ExceptionType} after {ElapsedMs}ms [CorrelationId: {CorrelationId}]; the exception propagates to the boundary, which logs it with its stack")]
    private static partial void LogCommandException(ILogger logger, string commandName, long elapsedMs, string correlationId, string exceptionType);

    // Debug: a caller that walked away is routine traffic, not an outcome an operator acts on.
    [LoggerMessage(Level = LogLevel.Debug, Message = "Command {CommandName} cancelled by the caller after {ElapsedMs}ms [CorrelationId: {CorrelationId}]")]
    private static partial void LogCommandCancelled(ILogger logger, string commandName, long elapsedMs, string correlationId);
}
