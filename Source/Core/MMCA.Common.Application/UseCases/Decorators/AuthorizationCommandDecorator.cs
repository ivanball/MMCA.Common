using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Application.UseCases.Decorators;

/// <summary>
/// Decorator that checks the command's required permission, and then its required second
/// authentication factor, before executing the inner handler. Commands that implement neither
/// <see cref="IRequiresPermission"/> nor <see cref="IRequiresMfa"/> pass through unchanged. When neither
/// a caller's role nor a permission claim on the principal grants the permission, or when an
/// <see cref="IRequiresMfa"/> command is
/// reached by a principal carrying no <c>mfa</c> claim, returns a failure result with
/// <see cref="ErrorType.Forbidden"/> without invoking the handler.
/// <para>
/// Registered directly inside the feature gate and outside logging, so a denied command never
/// starts a transaction, never touches the cache, and never runs validation, while a disabled
/// feature is still rejected first (a feature that is off must not leak the existence of the
/// permission that guards it).
/// </para>
/// <para>
/// This is a defense in depth layer, not a replacement for the endpoint's <c>[Authorize]</c>
/// policy: it moves the capability check next to the use case, so a command reached through a new
/// transport (gRPC, a scheduled job, another module) is checked the same way it is over HTTP.
/// </para>
/// </summary>
/// <typeparam name="TCommand">The command type.</typeparam>
/// <typeparam name="TResult">The result type (typically <see cref="Result"/> or <see cref="Result{T}"/>).</typeparam>
public sealed class AuthorizationCommandDecorator<TCommand, TResult>(
    ICommandHandler<TCommand, TResult> inner,
    ICurrentUserService currentUser,
    IPermissionRegistry permissionRegistry) : ICommandHandler<TCommand, TResult>
{
    /// <inheritdoc />
    public async Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        var denial = AuthorizationGate.Evaluate(command, currentUser, permissionRegistry, typeof(TCommand).Name);
        if (denial is null)
            return await inner.HandleAsync(command, cancellationToken).ConfigureAwait(false);

        return ResultFailure<TResult>.From([denial]);
    }
}
