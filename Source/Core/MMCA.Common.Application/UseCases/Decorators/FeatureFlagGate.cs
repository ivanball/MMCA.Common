using Microsoft.FeatureManagement;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// The feature-flag check shared by <see cref="FeatureGateCommandDecorator{TCommand, TResult}"/> and
/// <see cref="FeatureGateQueryDecorator{TQuery, TResult}"/>, so the two cannot drift (the same
/// shape as <see cref="AuthorizationGate"/>).
/// </summary>
internal static class FeatureFlagGate
{
    /// <summary>
    /// Returns the refusal for a request whose feature is switched off, or <see langword="null"/>
    /// when the request is not feature-gated or its feature is on.
    /// </summary>
    /// <param name="request">The command or query.</param>
    /// <param name="featureManager">The feature manager.</param>
    /// <returns>The <c>Feature.Disabled</c> error, or <see langword="null"/> to proceed.</returns>
    internal static async Task<Error?> EvaluateAsync(object? request, IFeatureManager featureManager)
    {
        if (request is not IFeatureGated featureGated
            || await featureManager.IsEnabledAsync(featureGated.FeatureName).ConfigureAwait(false))
        {
            return null;
        }

        // The message reaches the user verbatim, so it is the generic wording DisabledFeatureHandler
        // uses for a [FeatureGate] endpoint; the flag name is internal and stays out of it. API
        // consumers can branch on the Feature.Disabled code (an attribute-gated endpoint answers a
        // plain 404 instead).
        return Error.NotFoundError(
            "Feature.Disabled",
            "The requested feature is not currently available.");
    }
}
