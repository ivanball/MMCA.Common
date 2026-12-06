using Microsoft.FeatureManagement;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// Decorator that checks whether the query's feature flag is enabled before
/// executing the inner handler. Queries that do not implement <see cref="IFeatureGated"/>
/// pass through unchanged. When the feature is disabled, returns a failure result
/// with <see cref="ErrorType.NotFound"/> without invoking the handler.
/// <para>
/// Registered as the outermost standard decorator so that disabled features are
/// rejected immediately, before authorization, logging, caching, validation, or timeout work.
/// </para>
/// </summary>
/// <typeparam name="TQuery">The query type.</typeparam>
/// <typeparam name="TResult">The result type (typically <see cref="Result"/> or <see cref="Result{T}"/>).</typeparam>
public sealed class FeatureGateQueryDecorator<TQuery, TResult>(
    IQueryHandler<TQuery, TResult> inner,
    IFeatureManager featureManager) : IQueryHandler<TQuery, TResult>
{
    /// <inheritdoc />
    public async Task<TResult> HandleAsync(TQuery query, CancellationToken cancellationToken = default)
    {
        var disabled = await FeatureFlagGate.EvaluateAsync(query, featureManager).ConfigureAwait(false);
        return disabled is null
            ? await inner.HandleAsync(query, cancellationToken).ConfigureAwait(false)
            : ResultFailure<TResult>.From([disabled]);
    }
}
