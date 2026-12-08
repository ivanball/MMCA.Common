using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Users.UseCases.ChangePreferences;

/// <summary>
/// The shared preference-write workflow (ADR-027 culture / ADR-028 theme). Each request field defaults
/// to the stored value when <see langword="null"/>, so updating one preference never clears the other.
/// </summary>
/// <remarks>
/// The command record is app-side (<typeparamref name="TCommand"/>): each app declares its own, and
/// the same type parameter flows through its auth controller base and command validator. The base
/// reads it only through <see cref="IUserScopedCommand{TRequest}"/>; the payload record
/// (<see cref="ChangePreferencesRequest"/>) is shared.
/// </remarks>
/// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
/// <typeparam name="TCommand">The app's change-preferences command record.</typeparam>
public abstract partial class ChangePreferencesHandlerBase<TUser, TCommand>(
    IUnitOfWork unitOfWork,
    ILogger logger) : ICommandHandler<TCommand, Result>
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>, IUserPreferences
    where TCommand : IUserScopedCommand<ChangePreferencesRequest>
{
    /// <summary>Error code for a missing request, the code the validator answers under too.</summary>
    private const string PreferencesRequiredCode = "User.Preferences.Required";

    /// <summary>The unit of work (exposed for app-level extensions).</summary>
    protected IUnitOfWork UnitOfWork => unitOfWork;

    /// <summary>
    /// The name reported as the <c>source</c> of any error this handler returns. Defaults to the
    /// runtime type name, so an app subclass named <c>ChangePreferencesHandler</c> reports that name
    /// in the error payload.
    /// </summary>
    protected virtual string HandlerName => GetType().Name;

    /// <inheritdoc />
    public async Task<Result> HandleAsync(
        TCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        // The validator refuses a missing request first, under the same code; this check keeps a host
        // that has not declared its validator subclass from failing with a null reference instead.
        if (command.Request is null)
        {
            return Result.Failure(Error.Validation(PreferencesRequiredCode, "Preferences are required.", HandlerName, nameof(command.Request)));
        }

        var repository = unitOfWork.GetRepository<TUser, UserIdentifierType>();
        var user = await repository.GetByIdAsync(command.UserId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure(Error.NotFound.WithSource(HandlerName).WithTarget(typeof(TUser).Name));
        }

        var result = user.UpdatePreferences(
            command.Request.Culture ?? user.PreferredCulture,
            command.Request.Theme ?? user.PreferredTheme);
        if (result.IsSuccess)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            PreferencesChanged(logger, command.UserId);
        }

        return result;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "User {UserId} preferences changed")]
    private static partial void PreferencesChanged(ILogger logger, UserIdentifierType userId);
}
