using System.Security.Claims;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Application.Auth.Administration;

/// <summary>
/// Takes the second factor off an account whose holder lost it, phone and recovery codes both, on the word of
/// a member of staff who checked who is asking. Opt-in: the endpoint behind
/// <c>UsersAdminControllerBase</c> answers 404 until the app registers one, normally derived from
/// <see cref="TwoFactorRemovalServiceBase{TUser}"/>.
/// </summary>
public interface ITwoFactorRemovalService
{
    /// <summary>
    /// Removes the account's second factor, signs it out everywhere and tells the person by email.
    /// </summary>
    /// <param name="actor">The member of staff. Never the account itself.</param>
    /// <param name="userId">The account.</param>
    /// <param name="identityCheck">
    /// How the staff member made sure who is asking, in their own words. It is kept on the account's history.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether the person was told, or why nothing was removed.</returns>
    Task<Result<TwoFactorRemovalResponse>> RemoveAsync(
        ClaimsPrincipal actor,
        UserIdentifierType userId,
        string? identityCheck,
        CancellationToken cancellationToken = default);
}
