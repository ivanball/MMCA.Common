using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// Decorator that checks the query's required permission, and then its required second
/// authentication factor, before executing the inner handler. Queries that implement neither
/// <see cref="IRequiresPermission"/> nor <see cref="IRequiresMfa"/> pass through unchanged. When neither
/// a caller's role nor a permission claim on the principal grants the permission, or when an
/// <see cref="IRequiresMfa"/> query is
/// reached by a principal carrying no <c>mfa</c> claim, returns a failure result with
/// <see cref="ErrorType.Forbidden"/> without invoking the handler.
/// <para>
/// Registered directly inside the feature gate and outside logging and caching, so a denied query
/// neither reads nor populates the cache. That ordering is load-bearing: a cache lookup placed
/// before the permission check would serve another caller's cached rows to a principal who is not
/// allowed to run the query at all.
/// </para>
/// </summary>
/// <typeparam name="TQuery">The query type.</typeparam>
/// <typeparam name="TResult">The result type (typically <see cref="Result"/> or <see cref="Result{T}"/>).</typeparam>
public sealed class AuthorizationQueryDecorator<TQuery, TResult>(
    IQueryHandler<TQuery, TResult> inner,
    ICurrentUserService currentUser,
    IPermissionRegistry permissionRegistry) : IQueryHandler<TQuery, TResult>
{
    /// <inheritdoc />
    public async Task<TResult> HandleAsync(TQuery query, CancellationToken cancellationToken = default)
    {
        var denial = AuthorizationGate.Evaluate(query, currentUser, permissionRegistry, typeof(TQuery).Name);
        if (denial is null)
            return await inner.HandleAsync(query, cancellationToken).ConfigureAwait(false);

        return ResultFailure<TResult>.From([denial]);
    }
}
