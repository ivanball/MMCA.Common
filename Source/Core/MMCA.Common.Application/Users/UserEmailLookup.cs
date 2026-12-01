using System.Linq.Expressions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Users;

/// <summary>
/// The one find-the-account-by-address lookup the shared identity workflows use: password sign-in
/// (<c>AuthenticationServiceBase</c>), forgot password, the email-confirmation send and both sign-in-link
/// workflows. The account type supplies only its address (<see cref="IEmailIdentifiedUser"/>).
/// </summary>
/// <remarks>
/// The read is untracked (the workflows re-fetch the account tracked by id before changing it) and keeps
/// the soft-delete filter, so an erased or deleted account is never found by its old address.
/// </remarks>
public static class UserEmailLookup
{
    /// <summary>
    /// The predicate matching the account whose address equals <paramref name="email"/>. Written against
    /// <see cref="IEmailIdentifiedUser.Email"/>, which EF binds to the aggregate's own mapped column, so
    /// it translates to SQL; an app's existence check (<c>EmailExistsAsync</c>) can reuse it.
    /// </summary>
    /// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
    /// <param name="email">The normalized address; <see langword="null"/> matches no account.</param>
    /// <returns>The translatable predicate.</returns>
    public static Expression<Func<TUser, bool>> HasEmail<TUser>(Email? email)
        where TUser : class, IEmailIdentifiedUser =>
        user => user.Email == email;

    /// <summary>Reads the account with the given address, untracked, or <see langword="null"/>.</summary>
    /// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
    /// <param name="users">The repository the workflow reads through.</param>
    /// <param name="email">The normalized address.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The matching account, or <see langword="null"/>.</returns>
    internal static Task<TUser?> FindUntrackedByEmailAsync<TUser>(
        this IEntityQuerier<TUser, UserIdentifierType> users,
        Email? email,
        CancellationToken cancellationToken)
        where TUser : AuditableBaseEntity<UserIdentifierType>, IEmailIdentifiedUser =>
        users.FirstOrDefaultAsync(HasEmail<TUser>(email), asTracking: false, cancellationToken: cancellationToken);
}
