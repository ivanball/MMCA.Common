using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts.Seeding;

/// <summary>
/// Seeds an app-supplied list of user accounts (development/test accounts, or a deployment's first
/// administrator). The per-account idiom (normalize the email, skip if it already exists, optionally
/// skip if someone already holds the role, hash the password, build the aggregate, add, save) lives
/// here once for every app Identity module.
/// </summary>
/// <remarks>
/// <para>
/// Two things stay app-specific and are reached only through hooks:
/// <list type="bullet">
///   <item><see cref="CreateUser"/> - the apps' <c>User.Create(...)</c> factories take the same
///     values in <b>different parameter orders</b>, and only the app can spell its own role
///     vocabulary, so the base never constructs the aggregate itself.</item>
///   <item><see cref="EmailExistsAsync"/> - the existence predicate is written against the app's
///     concrete <c>User</c> (never an interface member), so EF translates it against the concrete
///     entity's own mapping. This mirrors <c>AuthenticationServiceBase&lt;TUser&gt;</c>.</item>
/// </list>
/// A third hook, <see cref="RoleHolderExistsAsync"/>, is needed only by an app that marks an account
/// <see cref="SeedAccount.OnlyWhenRoleUnheld"/>: it is asked for a marked account only, and only after
/// <see cref="EmailExistsAsync"/> found no account with that email. Its default throws, so a marked
/// account in an app that never answers the question fails the seed instead of being created or
/// skipped silently.
/// </para>
/// <para>
/// <strong>First administrator:</strong> an account with no <see cref="SeedAccount.Password"/>, marked
/// <see cref="SeedAccount.OnlyWhenRoleUnheld"/>, seeds a deployment's first administrator with no
/// credential in configuration. The seeder stores the hash of a random secret it discards, so the
/// account can be entered only through the password reset flow. The invitation or reset email that
/// starts that flow is the app's job: the framework sends nothing.
/// </para>
/// <para>
/// <see cref="SeedAsync"/> seeds every account it is given: this type has no gate. Whether sample
/// accounts are seeded at all is the caller's decision, made in the app's <c>IModuleSeeder</c> before
/// it constructs and runs this seeder (typically on a configuration flag such as
/// <c>Seeding:IncludeSampleUsers</c>, default false, so a production host that sets nothing seeds no
/// accounts). Each account is saved individually, so one invalid account cannot roll back the others.
/// </para>
/// <para>
/// <strong>Concurrent replicas:</strong> the per-account idiom is check-then-insert, so two replicas
/// starting together on a database that lacks an account both pass the existence check and both
/// insert. The slower save is rejected by the unique index on the email. Each account is saved
/// through <see cref="DbSeeder.SaveToleratingConcurrentSeedAsync"/>, which reads that rejection as a
/// lost race (the winner wrote the very account this run meant to write) and discards the failed
/// save; the skip is logged and seeding continues with the next account. Every other save failure
/// still propagates.
/// </para>
/// <para>
/// <strong>Security notice:</strong> seed passwords are deliberately weak plaintext values for
/// local development convenience. Deployed environments must disable password seeding, supply
/// environment-sourced secrets, or seed accounts with no password.
/// </para>
/// </remarks>
/// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
/// <param name="unitOfWork">The unit of work the accounts are written through.</param>
/// <param name="passwordHasher">The hasher applied to each account's plaintext seed password.</param>
/// <param name="logger">Receives one line per account lost to a concurrent replica's seed.</param>
public abstract partial class IdentityModuleDbSeederBase<TUser>(
    IUnitOfWork unitOfWork,
    IPasswordHasher passwordHasher,
    ILogger logger) : DbSeeder
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>
{
    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// Initializes a new instance of the <see cref="IdentityModuleDbSeederBase{TUser}"/> class
    /// that logs nothing.
    /// </summary>
    /// <param name="unitOfWork">The unit of work the accounts are written through.</param>
    /// <param name="passwordHasher">The hasher applied to each account's plaintext seed password.</param>
    protected IdentityModuleDbSeederBase(IUnitOfWork unitOfWork, IPasswordHasher passwordHasher)
        : this(unitOfWork, passwordHasher, NullLogger.Instance)
    {
    }

    /// <summary>The unit of work the accounts are written through.</summary>
    protected IUnitOfWork UnitOfWork { get; } = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));

    /// <summary>The hasher applied to each account's plaintext seed password (ADR-032).</summary>
    protected IPasswordHasher PasswordHasher { get; } = passwordHasher ?? throw new ArgumentNullException(nameof(passwordHasher));

    /// <summary>The accounts to seed, in order.</summary>
    protected abstract IReadOnlyList<SeedAccount> Accounts { get; }

    /// <inheritdoc />
    public override async Task SeedAsync(CancellationToken cancellationToken)
    {
        foreach (var account in Accounts)
        {
            await SeedAccountAsync(account, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether an account with this email already exists. Implement with a predicate on the app's
    /// concrete <c>User</c> (e.g. <c>u =&gt; u.Email == email</c>).
    /// </summary>
    /// <param name="email">The normalized email value object; <see langword="null"/> when the seed
    /// address failed validation, in which case no user can match it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when the account is already seeded.</returns>
    protected abstract Task<bool> EmailExistsAsync(Email? email, CancellationToken cancellationToken);

    /// <summary>
    /// Whether any account already holds this role. Asked only for an account marked
    /// <see cref="SeedAccount.OnlyWhenRoleUnheld"/>, and only after <see cref="EmailExistsAsync"/>
    /// found no account with its email. Override with a predicate on the app's concrete <c>User</c>
    /// (e.g. <c>u =&gt; u.Role == role</c>, spelled in the app's role vocabulary).
    /// </summary>
    /// <param name="role">The role as <see cref="SeedAccount.Role"/> spells it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when an account holds the role (the marked account is
    /// skipped); <see langword="false"/> when none does (it is created).</returns>
    /// <exception cref="InvalidOperationException">Always, unless overridden: an app that marks an
    /// account must answer this question.</exception>
    protected virtual Task<bool> RoleHolderExistsAsync(string role, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(
            $"A seed account for role '{role}' is marked {nameof(SeedAccount.OnlyWhenRoleUnheld)}, but "
            + $"{GetType().Name} does not override {nameof(RoleHolderExistsAsync)}. Override it to answer "
            + "whether any account already holds the role.");

    /// <summary>
    /// Creates the app's <c>User</c> from a seed account via its own domain factory.
    /// </summary>
    /// <param name="account">The account being seeded.</param>
    /// <param name="passwordHash">The hash of <see cref="SeedAccount.Password"/>, or of a discarded
    /// random secret when the account has no password.</param>
    /// <param name="passwordSalt">The salt paired with <paramref name="passwordHash"/>.</param>
    /// <returns>The created aggregate, or a failure (which skips this account silently).</returns>
    protected abstract Result<TUser> CreateUser(SeedAccount account, byte[] passwordHash, byte[] passwordSalt);

    private async Task SeedAccountAsync(SeedAccount account, CancellationToken cancellationToken)
    {
        // Normalize to the Email value object so the EF predicate compares same-typed converted values.
        var email = Email.Create(account.Email).Value;

        var exists = await EmailExistsAsync(email, cancellationToken).ConfigureAwait(false);
        if (exists)
        {
            return;
        }

        if (account.OnlyWhenRoleUnheld
            && await RoleHolderExistsAsync(account.Role, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var (hash, salt) = PasswordHasher.HashPassword(account.Password ?? CreateUnusableSecret());
        var userResult = CreateUser(account, hash, salt);
        if (!userResult.TryGetValue(out var user))
        {
            return;
        }

        var repository = UnitOfWork.GetRepository<TUser, UserIdentifierType>();
        await repository.AddAsync(user, cancellationToken).ConfigureAwait(false);

        var saved = await SaveToleratingConcurrentSeedAsync(UnitOfWork, cancellationToken).ConfigureAwait(false);
        if (!saved)
        {
            // Lost the insert race to a concurrent replica seeding the same account (see the type
            // remarks): its row is the one this run meant to write, so move on to the next account.
            LogSeedAccountAlreadySeededConcurrently(_logger, typeof(TUser).Name);
        }
    }

    // The stand-in for an absent password: 32 bytes of cryptographic randomness, base64-encoded so
    // the hasher accepts it. It lives only for the HashPassword call and is never logged or kept, so
    // nothing can verify against the stored hash and only the password reset flow opens the account.
    private static string CreateUnusableSecret() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "A seed {UserType} account was inserted concurrently by another instance; skipping it and continuing with the next account")]
    private static partial void LogSeedAccountAlreadySeededConcurrently(ILogger logger, string userType);
}
