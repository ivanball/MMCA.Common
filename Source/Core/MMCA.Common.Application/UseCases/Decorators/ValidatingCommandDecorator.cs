using FluentValidation;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// Decorator that automatically validates the command using EVERY registered
/// <see cref="IValidator{T}"/> before invoking the inner handler. If any of them fails, the handler
/// is never called and a <see cref="Result"/> failure containing the union of their validation
/// errors is returned immediately.
/// <para>
/// This eliminates the need for handlers to inject and call <see cref="IValidator{T}"/> manually.
/// Commands without a registered validator pass through to the handler unchanged.
/// </para>
/// <para>
/// All registered validators run, not just the first one: a command commonly carries a
/// module-authored validator beside a framework or cross-cutting one, and honoring only the first
/// registration turns the others into dead code whose rules are silently unenforced. Running them
/// all also means the caller sees every broken rule in one response instead of one per round trip.
/// </para>
/// <para>
/// Placed inside <see cref="CachingCommandDecorator{TCommand, TResult}"/> (inside
/// <see cref="LoggingCommandDecorator{TCommand, TResult}"/> when the host has not opted into query
/// caching) and outside <see cref="TimeoutCommandDecorator{TCommand, TResult}"/> and
/// <see cref="TransactionalCommandDecorator{TCommand, TResult}"/>, so an invalid command
/// short-circuits before its execution budget starts and before a database transaction is started.
/// </para>
/// </summary>
/// <typeparam name="TCommand">The command type to validate.</typeparam>
/// <typeparam name="TResult">The result type (typically <see cref="Result"/> or <see cref="Result{T}"/>).</typeparam>
public sealed partial class ValidatingCommandDecorator<TCommand, TResult>(
    ICommandHandler<TCommand, TResult> inner,
    IEnumerable<IValidator<TCommand>> validators,
    ILogger<ValidatingCommandDecorator<TCommand, TResult>> logger) : ICommandHandler<TCommand, TResult>
{
    private readonly IValidator<TCommand>[] _validators = [.. validators];

    /// <inheritdoc />
    public async Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        if (_validators.Length == 0)
        {
            return await inner.HandleAsync(command, cancellationToken).ConfigureAwait(false);
        }

        var errors = await ValidationGate.ValidateAsync(command, _validators, cancellationToken).ConfigureAwait(false);
        if (errors is null)
        {
            return await inner.HandleAsync(command, cancellationToken).ConfigureAwait(false);
        }

        LogValidationFailure(errors);
        return ResultFailure<TResult>.From(errors);
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Validation failed for command '{CommandName}' with {ErrorCount} error(s)")]
    private static partial void LogValidationFailure(
        ILogger logger,
        string commandName,
        int errorCount);

    private void LogValidationFailure(List<Error> errors) =>
        LogValidationFailure(logger, typeof(TCommand).Name, errors.Count);
}
