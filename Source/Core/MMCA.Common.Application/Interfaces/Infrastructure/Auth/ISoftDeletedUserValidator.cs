namespace MMCA.Common.Application.Interfaces.Infrastructure.Auth;

/// <summary>
/// Validates whether a user account has been soft-deleted (BR-133).
/// Supplied by the Identity module, which registers the framework's <c>SoftDeletedUserValidator</c>
/// closed over its own <c>User</c> aggregate, so other modules never reference that domain type.
/// </summary>
public interface ISoftDeletedUserValidator
{
    /// <summary>
    /// Checks if the user with the given ID has been soft-deleted.
    /// </summary>
    /// <param name="userId">The user ID to check.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> if the user is soft-deleted; otherwise <see langword="false"/>.</returns>
    Task<bool> IsUserSoftDeletedAsync(UserIdentifierType userId, CancellationToken cancellationToken = default);
}
