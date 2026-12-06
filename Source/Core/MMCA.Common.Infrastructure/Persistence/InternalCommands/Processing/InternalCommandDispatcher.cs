using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;

/// <summary>
/// Runs one deserialized command through the ordinary CQRS pipeline by resolving
/// <c>ICommandHandler&lt;TCommand, Result&gt;</c> from a scope.
/// <para>
/// Resolving the CLOSED handler interface is the whole point: the pipeline decorators wrap every
/// closed <c>ICommandHandler&lt;,&gt;</c> registration, so whatever comes back from the container is
/// already wrapped in the view-as guard, the feature gate, the authorization check, logging, cache
/// invalidation (when query caching is on), validation, the timeout budget and the transaction
/// (and, outermost, the profiling layer when <c>AddApplicationProfiling</c> is on). A deferred
/// execution is therefore the same execution a controller would have got, not a parallel path that
/// has to re-implement any of it.
/// </para>
/// </summary>
internal static class InternalCommandDispatcher
{
    /// <summary>
    /// One compiled invoker per command type. Building it costs a
    /// <see cref="MethodInfo.MakeGenericMethod"/> and a delegate creation; the queue would otherwise
    /// pay both plus a <c>MethodInfo.Invoke</c> on every row it executes.
    /// </summary>
    private static readonly ConcurrentDictionary<Type, Func<IServiceProvider, IInternalCommand, CancellationToken, Task<Result?>>> Invokers = new();

    /// <summary>One compiled dead-letter notifier per command type, built like <see cref="Invokers"/>.</summary>
    private static readonly ConcurrentDictionary<Type, Func<IServiceProvider, IInternalCommand, InternalCommandDeadLetterNotice, CancellationToken, Task>> DeadLetterNotifiers = new();

#pragma warning disable S3011 // The target is this same class's own private generic method, looked up by nameof so a rename cannot silently break it. Nothing external is reached and no accessibility boundary of another type is crossed; the alternative would be widening the method's visibility purely to satisfy the rule.
    private static readonly MethodInfo InvokeDefinition =
        typeof(InternalCommandDispatcher).GetMethod(nameof(InvokeAsync), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("InternalCommandDispatcher.InvokeAsync is missing.");

    private static readonly MethodInfo NotifyDeadLetterDefinition =
        typeof(InternalCommandDispatcher).GetMethod(nameof(NotifyDeadLetterCoreAsync), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("InternalCommandDispatcher.NotifyDeadLetterCoreAsync is missing.");
#pragma warning restore S3011

    /// <summary>
    /// Executes <paramref name="command"/> using the handler registered in
    /// <paramref name="serviceProvider"/>.
    /// </summary>
    /// <param name="serviceProvider">The execution scope's provider.</param>
    /// <param name="command">The deserialized command.</param>
    /// <param name="cancellationToken">Cancellation token, cancelled on host shutdown.</param>
    /// <returns>
    /// The handler's result, or <see langword="null"/> when this host registers no handler for the
    /// command. A missing handler is reported rather than thrown, because it is a deployment fact
    /// (the module that owns the command is disabled, or the row was written by a different service)
    /// and the caller records it on the row.
    /// </returns>
    internal static Task<Result?> ExecuteAsync(
        IServiceProvider serviceProvider,
        IInternalCommand command,
        CancellationToken cancellationToken)
    {
        var invoker = Invokers.GetOrAdd(command.GetType(), BuildInvoker);
        return invoker(serviceProvider, command, cancellationToken);
    }

    /// <summary>
    /// Runs every <see cref="IInternalCommandDeadLetterHandler{TCommand}"/> registered in
    /// <paramref name="serviceProvider"/> for the command's type. Each runs even when an earlier one
    /// throws; the failures are rethrown together once all have run.
    /// </summary>
    /// <param name="serviceProvider">A fresh scope's provider.</param>
    /// <param name="command">The dead-lettered command.</param>
    /// <param name="notice">Why the row was dead-lettered.</param>
    /// <param name="cancellationToken">Cancellation token, cancelled on host shutdown.</param>
    /// <returns>A task that completes when every callback has run.</returns>
    /// <exception cref="AggregateException">One or more callbacks threw.</exception>
    internal static Task NotifyDeadLetterAsync(
        IServiceProvider serviceProvider,
        IInternalCommand command,
        InternalCommandDeadLetterNotice notice,
        CancellationToken cancellationToken)
    {
        var notifier = DeadLetterNotifiers.GetOrAdd(
            command.GetType(),
            static commandType => NotifyDeadLetterDefinition
                .MakeGenericMethod(commandType)
                .CreateDelegate<Func<IServiceProvider, IInternalCommand, InternalCommandDeadLetterNotice, CancellationToken, Task>>());
        return notifier(serviceProvider, command, notice, cancellationToken);
    }

    private static async Task NotifyDeadLetterCoreAsync<TCommand>(
        IServiceProvider serviceProvider,
        IInternalCommand command,
        InternalCommandDeadLetterNotice notice,
        CancellationToken cancellationToken)
        where TCommand : IInternalCommand
    {
        List<Exception>? failures = null;
        foreach (var handler in serviceProvider.GetServices<IInternalCommandDeadLetterHandler<TCommand>>())
        {
            try
            {
                await handler.HandleAsync((TCommand)command, notice, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // One failing callback must not stop the others; the failures are rethrown together below
            catch (Exception ex)
#pragma warning restore CA1031
            {
                (failures ??= []).Add(ex);
            }
        }

        if (failures is not null)
        {
            throw new AggregateException(failures);
        }
    }

    private static Func<IServiceProvider, IInternalCommand, CancellationToken, Task<Result?>> BuildInvoker(
        Type commandType) =>
        InvokeDefinition
            .MakeGenericMethod(commandType)
            .CreateDelegate<Func<IServiceProvider, IInternalCommand, CancellationToken, Task<Result?>>>();

    /// <summary>
    /// The generic body the invoker closes over: resolve the decorated handler for one command type
    /// and call it. <c>GetService</c> rather than <c>GetRequiredService</c>, so an unhandled command
    /// reads as a null result the processor can record instead of an exception it has to classify.
    /// </summary>
    private static Task<Result?> InvokeAsync<TCommand>(
        IServiceProvider serviceProvider,
        IInternalCommand command,
        CancellationToken cancellationToken)
        where TCommand : IInternalCommand
    {
        var handler = serviceProvider.GetService<ICommandHandler<TCommand, Result>>();
        if (handler is null)
        {
            return Task.FromResult<Result?>(null);
        }

        // Task<T> is not covariant in T's nullability, so the non-null Task<Result> needs the
        // forgiving operator to flow out as Task<Result?>; the value itself is never null.
        return handler.HandleAsync((TCommand)command, cancellationToken)!;
    }
}
