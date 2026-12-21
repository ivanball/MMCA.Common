using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Seeding;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.ValueObjects.Contact;
using Moq;
using Moq.Protected;

namespace MMCA.Common.Infrastructure.Tests.Persistence.DbContexts.Seeding;

/// <summary>
/// A seed account marked "only when nobody holds this role": skipped while an account with that role
/// exists, created when none does. The app answers "does anyone hold this role" through a hook on the
/// base, as it answers <c>EmailExistsAsync</c>. An account without the mark ignores who holds the role,
/// and the skip-by-email check still applies to every account.
/// </summary>
public sealed class IdentityModuleDbSeederBaseRoleConditionTests
{
    /// <summary>
    /// The assumed name of the hook, a protected abstract or virtual method taking the role as the
    /// app spells it and a cancellation token, returning <c>Task&lt;bool&gt;</c> (true when an account
    /// holds the role). Reached by name so these tests compile before it exists.
    /// </summary>
    private const string RoleHook = "RoleHolderExistsAsync";

    // An obvious test placeholder, not a real credential.
    private const string PlaceholderPassword = "Placeholder-Pass-1";

    private readonly PasswordHasher _hasher = new();

    [Fact]
    public async Task SeedAsync_MarkedAccount_WhenSomeoneHoldsItsRole_IsSkipped()
    {
        var harness = CreateHarness(
            [SeedAccountFactory.Create("manager@example.com", PlaceholderPassword, "StoreManager", onlyWhenRoleUnheld: true)],
            heldRoles: ["StoreManager"]);

        await harness.Seeder.SeedAsync(CancellationToken.None);

        harness.Added.Should().BeEmpty("a deployment that already has an account in the role is left as it is");
    }

    [Fact]
    public async Task SeedAsync_MarkedAccount_WhenNobodyHoldsItsRole_IsCreated()
    {
        var harness = CreateHarness(
            [SeedAccountFactory.Create("manager@example.com", PlaceholderPassword, "StoreManager", onlyWhenRoleUnheld: true)],
            heldRoles: []);

        await harness.Seeder.SeedAsync(CancellationToken.None);

        harness.Added.Should().ContainSingle().Which.Role.Should().Be("StoreManager");
    }

    [Fact]
    public async Task SeedAsync_UnmarkedAccount_WhenSomeoneHoldsItsRole_IsStillCreated()
    {
        var harness = CreateHarness(
            [SeedAccountFactory.Create("member@example.com", PlaceholderPassword, "Member")],
            heldRoles: ["Member"]);

        await harness.Seeder.SeedAsync(CancellationToken.None);

        harness.Added.Should().ContainSingle(
            "an account without the mark is unaffected by who holds its role").Which.Role.Should().Be("Member");
    }

    [Fact]
    public async Task SeedAsync_MarkedAndUnmarkedAccountsInAHeldRole_OnlyTheUnmarkedOneIsCreated()
    {
        var harness = CreateHarness(
            [
                SeedAccountFactory.Create("first-admin@example.com", password: null, "Admin", onlyWhenRoleUnheld: true),
                SeedAccountFactory.Create("second-admin@example.com", PlaceholderPassword, "Admin"),
            ],
            heldRoles: ["Admin"]);

        await harness.Seeder.SeedAsync(CancellationToken.None);

        var user = harness.Added.Should().ContainSingle().Subject;
        harness.Seeder.EmailByUser[user].Should().Be("second-admin@example.com");
    }

    // The first-administrator case end to end: marked, no password, nobody in the role yet.
    [Fact]
    public async Task SeedAsync_MarkedAccountWithNoPassword_WhenNobodyHoldsItsRole_IsCreatedAndNoPasswordVerifies()
    {
        var harness = CreateHarness(
            [SeedAccountFactory.Create("first-admin@example.com", password: null, "Admin", onlyWhenRoleUnheld: true)],
            heldRoles: []);

        await harness.Seeder.SeedAsync(CancellationToken.None);

        var user = harness.Added.Should().ContainSingle().Subject;
        user.Role.Should().Be("Admin");
        _hasher.VerifyPassword("Password123!", user.PasswordHash, user.PasswordSalt).Should().BeFalse();
        _hasher.VerifyPassword("first-admin@example.com", user.PasswordHash, user.PasswordSalt).Should().BeFalse();
    }

    [Fact]
    public async Task SeedAsync_WhenTheEmailAlreadyExists_SkipsEveryAccountWhateverItsMarkOrPassword()
    {
        var harness = CreateHarness(
            [
                SeedAccountFactory.Create("first-admin@example.com", password: null, "Admin", onlyWhenRoleUnheld: true),
                SeedAccountFactory.Create("second-admin@example.com", password: null, "Admin"),
                SeedAccountFactory.Create("member@example.com", PlaceholderPassword, "Member"),
            ],
            heldRoles: []);
        harness.Seeder.ExistingEmails.UnionWith(["first-admin@example.com", "second-admin@example.com", "member@example.com"]);

        await harness.Seeder.SeedAsync(CancellationToken.None);

        harness.Added.Should().BeEmpty("an account whose email already exists is never seeded again, even when nobody holds its role");
        harness.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // An app that marks an account but never answers "does anyone hold this role" must fail at
    // start-up, never create or skip the account silently. A real sealed subclass that does not
    // override the hook, so the base's own default is what runs.
    [Fact]
    public async Task SeedAsync_MarkedAccount_WhenTheHookIsNotOverridden_ThrowsNamingTheHookAndTheRole()
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        var repository = new Mock<IRepository<TestSeedUser, UserIdentifierType>>();
        unitOfWork.Setup(x => x.GetRepository<TestSeedUser, UserIdentifierType>()).Returns(repository.Object);
        unitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);
        var account = SeedAccountFactory.Create("manager@example.com", password: null, "StoreManager", onlyWhenRoleUnheld: true);
        var sut = new TestIdentityModuleDbSeeder(unitOfWork.Object, _hasher, [account]);

        var seeding = () => sut.SeedAsync(CancellationToken.None);

        var thrown = await seeding.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain(RoleHook).And.Contain("StoreManager");
        sut.CreatedUsers.Should().BeEmpty();
        repository.Verify(x => x.AddAsync(It.IsAny<TestSeedUser>(), It.IsAny<CancellationToken>()), Times.Never);
        unitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // An unmarked account never reaches the hook, which keeps the throwing default harmless for
    // every app that marks nothing.
    [Fact]
    public async Task SeedAsync_UnmarkedAccounts_NeverAskTheRoleHook()
    {
        var harness = CreateHarness(
            [
                SeedAccountFactory.Create("admin@example.com", PlaceholderPassword, "Admin"),
                SeedAccountFactory.Create("member@example.com", password: null, "Member"),
            ],
            heldRoles: ["Admin", "Member"]);

        await harness.Seeder.SeedAsync(CancellationToken.None);

        harness.Added.Should().HaveCount(2);
        harness.Mock.Protected().Verify<Task<bool>>(
            RoleHook, Times.Never(), ItExpr.IsAny<string>(), ItExpr.IsAny<CancellationToken>());
    }

    // The email check comes first: a marked account that already exists is skipped before the
    // role question is asked.
    [Fact]
    public async Task SeedAsync_MarkedAccountWhoseEmailExists_NeverAsksTheRoleHook()
    {
        var harness = CreateHarness(
            [SeedAccountFactory.Create("manager@example.com", password: null, "StoreManager", onlyWhenRoleUnheld: true)],
            heldRoles: []);
        harness.Seeder.ExistingEmails.Add("manager@example.com");

        await harness.Seeder.SeedAsync(CancellationToken.None);

        harness.Added.Should().BeEmpty();
        harness.Mock.Protected().Verify<Task<bool>>(
            RoleHook, Times.Never(), ItExpr.IsAny<string>(), ItExpr.IsAny<CancellationToken>());
    }

    private Harness CreateHarness(IReadOnlyList<SeedAccount> accounts, IReadOnlyCollection<string> heldRoles)
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        var repository = new Mock<IRepository<TestSeedUser, UserIdentifierType>>();
        var added = new List<TestSeedUser>();

        repository.Setup(x => x.AddAsync(It.IsAny<TestSeedUser>(), It.IsAny<CancellationToken>()))
            .Callback<TestSeedUser, CancellationToken>((user, _) => added.Add(user))
            .Returns(Task.CompletedTask);
        unitOfWork.Setup(x => x.GetRepository<TestSeedUser, UserIdentifierType>()).Returns(repository.Object);
        unitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var seeder = new Mock<RoleConditionTestSeeder>(unitOfWork.Object, _hasher, accounts) { CallBase = true };
        seeder.Protected()
            .Setup<Task<bool>>(RoleHook, ItExpr.IsAny<string>(), ItExpr.IsAny<CancellationToken>())
            .Returns((string role, CancellationToken _) => Task.FromResult(heldRoles.Contains(role, StringComparer.Ordinal)));

        return new Harness(seeder.Object, added, unitOfWork, seeder);
    }

    private sealed record Harness(
        RoleConditionTestSeeder Seeder,
        List<TestSeedUser> Added,
        Mock<IUnitOfWork> UnitOfWork,
        Mock<RoleConditionTestSeeder> Mock);
}

/// <summary>
/// A seeder subclass whose role hook is left to Moq, supplied by name. Abstract so it compiles
/// today (the hook does not exist yet) and still compiles once the hook exists, abstract or virtual.
/// Public so Moq can proxy it.
/// </summary>
public abstract class RoleConditionTestSeeder : IdentityModuleDbSeederBase<TestSeedUser>
{
    private readonly IReadOnlyList<SeedAccount> _accounts;
    private int _nextId;

    protected RoleConditionTestSeeder(IUnitOfWork unitOfWork, IPasswordHasher passwordHasher, IReadOnlyList<SeedAccount> accounts)
        : base(unitOfWork, passwordHasher) => _accounts = accounts;

    public HashSet<string> ExistingEmails { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The seed email each created user came from (the test user carries no email).</summary>
    public Dictionary<TestSeedUser, string> EmailByUser { get; } = new(ReferenceEqualityComparer.Instance);

    protected override IReadOnlyList<SeedAccount> Accounts => _accounts;

    protected override Task<bool> EmailExistsAsync(Email? email, CancellationToken cancellationToken) =>
        Task.FromResult(email is not null && ExistingEmails.Contains(email.Value));

    protected override Result<TestSeedUser> CreateUser(SeedAccount account, byte[] passwordHash, byte[] passwordSalt)
    {
        ArgumentNullException.ThrowIfNull(account);

        var user = new TestSeedUser
        {
            Id = ++_nextId,
            Role = account.Role,
            PasswordHash = passwordHash,
            PasswordSalt = passwordSalt,
        };
        EmailByUser[user] = account.Email;
        return Result.Success(user);
    }
}
