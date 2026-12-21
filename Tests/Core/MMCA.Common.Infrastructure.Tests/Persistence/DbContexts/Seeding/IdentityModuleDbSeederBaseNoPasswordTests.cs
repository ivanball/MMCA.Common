using AwesomeAssertions;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Seeding;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.DbContexts.Seeding;

/// <summary>
/// A seed account with no password (a first administrator who sets their own through the password
/// reset flow). The account must exist with its role, yet no password may verify against what was
/// stored. Verification runs through the framework's real <see cref="PasswordHasher"/>, never a mock
/// that always answers no.
/// </summary>
public sealed class IdentityModuleDbSeederBaseNoPasswordTests
{
    private const string AdminEmail = "first-admin@example.com";

    // An obvious test placeholder, not a real credential.
    private const string PlaceholderPassword = "Placeholder-Pass-1";

    private readonly PasswordHasher _hasher = new();

    [Fact]
    public async Task SeedAsync_AccountWithNoPassword_IsCreatedWithItsRole()
    {
        var (sut, added, unitOfWork) = CreateSut([SeedAccountFactory.Create(AdminEmail, password: null, "Admin")]);

        await sut.SeedAsync(CancellationToken.None);

        added.Should().ContainSingle().Which.Role.Should().Be("Admin");
        unitOfWork.Verify(
            x => x.SaveChangesAsync(It.IsAny<CancellationToken>()),
            Times.Once,
            "the account is persisted, not only built");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData("Password123!")]
    [InlineData("Admin123!")]
    [InlineData(PlaceholderPassword)]
    [InlineData(AdminEmail)]
    [InlineData("FIRST-ADMIN@EXAMPLE.COM")]
    public async Task SeedAsync_AccountWithNoPassword_NoCandidatePasswordVerifiesAgainstWhatWasStored(string candidate)
    {
        var (sut, added, _) = CreateSut([SeedAccountFactory.Create(AdminEmail, password: null, "Admin")]);

        await sut.SeedAsync(CancellationToken.None);

        var user = added.Should().ContainSingle().Subject;
        Verifies(candidate, user.PasswordHash, user.PasswordSalt).Should().BeFalse(
            "an account seeded with no password can only be entered through the password reset flow");
    }

    [Fact]
    public async Task SeedAsync_TwoAccountsWithNoPassword_InTwoRuns_StoreDifferentHashes()
    {
        var (firstRun, firstAdded, _) = CreateSut([SeedAccountFactory.Create("first-admin@example.com", password: null, "Admin")]);
        var (secondRun, secondAdded, _) = CreateSut([SeedAccountFactory.Create("second-admin@example.com", password: null, "Admin")]);

        await firstRun.SeedAsync(CancellationToken.None);
        await secondRun.SeedAsync(CancellationToken.None);

        var first = firstAdded.Should().ContainSingle().Subject;
        var second = secondAdded.Should().ContainSingle().Subject;
        second.PasswordHash.Should().NotEqual(
            first.PasswordHash,
            "each password-less account stores the hash of its own random secret, never a shared constant");
    }

    // Allowed green pin: an account WITH a password behaves exactly as it does today. It passes
    // before and after the change by design.
    [Fact]
    public async Task SeedAsync_AccountWithAPassword_StoresAHashThatOnlyItsPasswordVerifies()
    {
        var (sut, added, _) = CreateSut([SeedAccountFactory.Create(AdminEmail, PlaceholderPassword, "Admin")]);

        await sut.SeedAsync(CancellationToken.None);

        var user = added.Should().ContainSingle().Subject;
        user.Role.Should().Be("Admin");
        Verifies(PlaceholderPassword, user.PasswordHash, user.PasswordSalt).Should().BeTrue();
        Verifies(AdminEmail, user.PasswordHash, user.PasswordSalt).Should().BeFalse();
        Verifies("Password123!", user.PasswordHash, user.PasswordSalt).Should().BeFalse();
    }

    // The real hasher refuses a null, empty or whitespace candidate with an ArgumentException rather
    // than answering false; a refused candidate is one that does not verify.
    private bool Verifies(string candidate, byte[] hash, byte[] salt)
    {
        try
        {
            return _hasher.VerifyPassword(candidate, hash, salt);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private (TestIdentityModuleDbSeeder Sut, List<TestSeedUser> Added, Mock<IUnitOfWork> UnitOfWork) CreateSut(
        IReadOnlyList<SeedAccount> accounts)
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        var repository = new Mock<IRepository<TestSeedUser, UserIdentifierType>>();
        var added = new List<TestSeedUser>();

        repository.Setup(x => x.AddAsync(It.IsAny<TestSeedUser>(), It.IsAny<CancellationToken>()))
            .Callback<TestSeedUser, CancellationToken>((user, _) => added.Add(user))
            .Returns(Task.CompletedTask);
        unitOfWork.Setup(x => x.GetRepository<TestSeedUser, UserIdentifierType>()).Returns(repository.Object);
        unitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        return (new TestIdentityModuleDbSeeder(unitOfWork.Object, _hasher, accounts), added, unitOfWork);
    }
}
