using Microsoft.FeatureManagement;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// Decorator that checks whether the command's feature flag is enabled before
/// executing the inner handler. Commands that do not implement <see cref="IFeatureGated"/>
/// pass through unchanged. When the feature is disabled, returns a failure result
/// with <see cref="ErrorType.NotFound"/> without invoking the handler.
/// <para>
/// Registered directly inside <see cref="ViewAsCommandDecorator{TCommand, TResult}"/> and outside
/// every other standard decorator, so that disabled features are rejected immediately, before
/// authorization, logging, caching, validation, timeout or transaction work.
/// </para>
/// </summary>
/// <typeparam name="TCommand">The command type.</typeparam>
/// <typeparam name="TResult">The result type (typically <see cref="Result"/> or <see cref="Result{T}"/>).</typeparam>
public sealed class FeatureGateCommandDecorator<TCommand, TResult>(
    ICommandHandler<TCommand, TResult> inner,
    IFeatureManager featureManager) : ICommandHandler<TCommand, TResult>
{
    /// <inheritdoc />
    public async Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        var disabled = await FeatureFlagGate.EvaluateAsync(command, featureManager).ConfigureAwait(false);
        return disabled is null
            ? await inner.HandleAsync(command, cancellationToken).ConfigureAwait(false)
            : ResultFailure<TResult>.From([disabled]);
    }
}
