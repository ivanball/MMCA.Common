namespace MMCA.Common.Infrastructure.Persistence.DbContexts.Seeding;

/// <summary>
/// One account for <see cref="IdentityModuleDbSeederBase{TUser}"/> to create.
/// </summary>
/// <remarks>
/// <strong>Security notice:</strong> seed credentials are plaintext by construction, so a list that
/// carries passwords is development-only data. Gate it in the app's <c>IModuleSeeder</c> (the caller of
/// <see cref="IdentityModuleDbSeederBase{TUser}.SeedAsync"/>, typically on a configuration flag that
/// defaults to false) or replace it with environment-sourced secrets before running a seeder in a
/// deployed environment. An account with no <see cref="Password"/> carries no credential at all, which
/// is the shape for a deployed environment's first administrator (see <see cref="OnlyWhenRoleUnheld"/>).
/// </remarks>
/// <param name="Email">The account email; also the idempotency key ("already seeded?" check).</param>
/// <param name="Password">The plaintext password, hashed by the seeder before persistence; or
/// <see langword="null"/> for an account with no password. The seeder then stores the hash of a random
/// secret it generates and discards at once, so no password verifies against the account and it can be
/// entered only through the password reset flow. Sending the invitation or reset email that starts
/// that flow is the app's job: the framework sends nothing.</param>
/// <param name="Role">The role to create the account with, as the app's role vocabulary spells it.</param>
/// <param name="FirstName">The given name, when the app's <c>User</c> carries one.</param>
/// <param name="LastName">The family name, when the app's <c>User</c> carries one.</param>
public sealed record SeedAccount(
    string Email,
    string? Password,
    string Role,
    string? FirstName = null,
    string? LastName = null)
{
    /// <summary>
    /// Gets a value indicating whether this account is seeded only when no account holds its
    /// <see cref="Role"/> yet. Default <see langword="false"/>: the account is seeded whoever holds the
    /// role. When <see langword="true"/>, the seeder asks
    /// <see cref="IdentityModuleDbSeederBase{TUser}.RoleHolderExistsAsync"/> after the email check
    /// found no account, and skips this one when the answer is <see langword="true"/>.
    /// </summary>
    public bool OnlyWhenRoleUnheld { get; init; }
}
