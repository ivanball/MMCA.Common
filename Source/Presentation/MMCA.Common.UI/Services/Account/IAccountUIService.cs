using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.UI.Services.Account;

/// <summary>
/// The signed-in user's own account operations behind the profile's shared actions. Registered by
/// <c>AddUIShared</c>; it calls the <c>users</c> endpoints a host's identity module serves, and the API
/// decides who may act on which account.
/// </summary>
public interface IAccountUIService
{
    /// <summary>Deletes the account and erases its personal data (<c>DELETE users/{userId}</c>).</summary>
    /// <param name="userId">The account to erase.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success, or the API's failure. Only the caller's own cancellation throws.</returns>
    Task<Result> DeleteAsync(UserIdentifierType userId, CancellationToken cancellationToken = default);
}
