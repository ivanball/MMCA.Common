using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Users.UseCases.ChangePassword;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using Moq;

namespace MMCA.Common.Application.Tests.Users;

/// <summary>
/// Exercises the shared password-change workflow (ADR-032): verify-before-write ordering, the
/// no-save-on-invariant-failure rule, and the error payload the app handlers reported before the hoist.
/// </summary>
public sealed class ChangePasswordHandlerBaseTests
{
    private static readonly byte[] NewHash = [7, 7, 7];
    private static readonly byte[] NewSalt = [8, 8, 8];

    [Fact]
    public async Task HandleAsync_WhenUserMissing_ReturnsNotFoundWithHandlerSourceAndEntityTarget()
    {
        var (sut, mocks) = CreateSut();
        mocks.Repository
            .Setup(x => x.GetByIdAsync(404, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TestIdentityUser?)null);

        Result result = await sut.HandleAsync(new TestChangePasswordCommand(404, new ChangePasswordRequest("old", "new")));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Type == ErrorType.NotFound
            && e.Source == nameof(TestChangePasswordHandler)
            && e.Target == nameof(TestIdentityUser));
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenCurrentPasswordWrong_ReturnsUnauthorizedWithoutHashingOrSaving()
    {
        var (sut, mocks) = CreateSut();
        ArrangeUser(mocks, new TestIdentityUser { Id = 1 });
        mocks.PasswordHasher
            .Setup(x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .Returns(false);

        Result result = await sut.HandleAsync(new TestChangePasswordCommand(1, new ChangePasswordRequest("wrong", "new")));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == "Auth.InvalidCurrentPassword" && e.Type == ErrorType.Unauthorized);
        mocks.PasswordHasher.Verify(x => x.HashPassword(It.IsAny<string>()), Times.Never);
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenCurrentPasswordCorrect_WritesNewMaterialAndSaves()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestIdentityUser { Id = 1 };
        ArrangeUser(mocks, user);

        Result result = await sut.HandleAsync(new TestChangePasswordCommand(1, new ChangePasswordRequest("old", "new")));

        result.IsSuccess.Should().BeTrue();
        user.PasswordHash.Should().BeEquivalentTo(NewHash);
        user.PasswordSalt.Should().BeEquivalentTo(NewSalt);
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenAggregateRejectsChange_ReturnsFailureWithoutSaving()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestIdentityUser
        {
            Id = 1,
            ForcedFailure = Error.Invariant("User.PasswordReused", "New password must differ."),
        };
        ArrangeUser(mocks, user);

        Result result = await sut.HandleAsync(new TestChangePasswordCommand(1, new ChangePasswordRequest("old", "new")));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "User.PasswordReused");
        mocks.UnitOfWork.Verify(
            x => x.SaveChangesAsync(It.IsAny<CancellationToken>()),
            Times.Never,
            "an invariant failure must not persist");
    }

    [Fact]
    public async Task HandleAsync_WhenTheAccountHasNoStoredCredential_IsRejectedWithoutVerifyingAgainstIt()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestIdentityUser { Id = 1 };
        user.SeedCredential([], []);
        ArrangeUser(mocks, user);

        Result result = await sut.HandleAsync(new TestChangePasswordCommand(1, new ChangePasswordRequest("anything", "new")));

        result.IsFailure.Should().BeTrue(
            "an external-OAuth account has no current password to prove, so it has no change-password path");
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.InvalidCurrentPassword");
        mocks.PasswordHasher.Verify(
            x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()),
            Times.Never);
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenTheChangeSucceeds_RevokesEveryLiveRefreshSession()
    {
        var (sut, mocks) = CreateSut();
        ArrangeUser(mocks, new TestIdentityUser { Id = 1 });
        var live = CreateSession(1);
        mocks.RefreshSessions
            .Setup(x => x.GetUnrevokedByUserAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([live]);

        Result result = await sut.HandleAsync(new TestChangePasswordCommand(1, new ChangePasswordRequest("old", "new")));

        result.IsSuccess.Should().BeTrue();
        live.RevokedAt.Should().NotBeNull(
            "rotating the credential must evict a stolen refresh chain, or the remediation does not remediate");
        mocks.RefreshSessions.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenTheChangeFails_LeavesLiveSessionsAlone()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestIdentityUser
        {
            Id = 1,
            ForcedFailure = Error.Invariant("User.PasswordReused", "New password must differ."),
        };
        ArrangeUser(mocks, user);
        var live = CreateSession(1);
        mocks.RefreshSessions
            .Setup(x => x.GetUnrevokedByUserAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([live]);

        Result result = await sut.HandleAsync(new TestChangePasswordCommand(1, new ChangePasswordRequest("old", "new")));

        result.IsFailure.Should().BeTrue();
        live.RevokedAt.Should().BeNull("the credential never changed, so nothing had to be evicted");
    }

    [Fact]
    public async Task HandleAsync_WhenCurrentPasswordWrong_CountsAFailedAttemptAgainstTheAccount()
    {
        // M108: a wrong current password feeds the per-account lockout.
        var (sut, mocks) = CreateSut();
        ArrangeUser(mocks, new TestIdentityUser { Id = 1 });
        mocks.PasswordHasher
            .Setup(x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .Returns(false);

        await sut.HandleAsync(new TestChangePasswordCommand(1, new ChangePasswordRequest("wrong", "new")));

        mocks.LoginProtection.Verify(
            x => x.IncrementFailedAttemptsAsync("password-change:1", It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenTheAccountIsLockedOut_ReturnsTheLockoutWithoutVerifying()
    {
        var (sut, mocks) = CreateSut();
        ArrangeUser(mocks, new TestIdentityUser { Id = 1 });
        mocks.LoginProtection
            .Setup(x => x.CheckLockoutAsync("password-change:1", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.TooManyRequests("Auth.TooManyAttempts", "Too many attempts.")));

        Result result = await sut.HandleAsync(new TestChangePasswordCommand(1, new ChangePasswordRequest("old", "new")));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Auth.TooManyAttempts" && e.Type == ErrorType.TooManyRequests);
        mocks.PasswordHasher.Verify(
            x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()),
            Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenCurrentPasswordCorrect_ResetsTheFailedAttemptCounter()
    {
        var (sut, mocks) = CreateSut();
        ArrangeUser(mocks, new TestIdentityUser { Id = 1 });

        await sut.HandleAsync(new TestChangePasswordCommand(1, new ChangePasswordRequest("old", "new")));

        mocks.LoginProtection.Verify(
            x => x.ResetFailedAttemptsAsync("password-change:1", It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_RevokesTheSessionsBeforeSavingThePassword()
    {
        // M240: a failure between two separate saves must never leave a new password with the old
        // sessions alive, so the revocation is persisted first.
        var (sut, mocks) = CreateSut();
        var order = ArrangeLiveSessionAndRecordSaves(mocks);

        Result result = await sut.HandleAsync(new TestChangePasswordCommand(1, new ChangePasswordRequest("old", "new")));

        result.IsSuccess.Should().BeTrue();
        order.Should().Equal("revoke", "save");
    }

    [Fact]
    public async Task HandleAsync_WhenTheRevokeFails_LeavesThePasswordUnsaved()
    {
        var (sut, mocks) = CreateSut();
        ArrangeLiveSessionAndRecordSaves(mocks);
        mocks.RefreshSessions
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("session store unavailable"));

        Func<Task> act = () => sut.HandleAsync(new TestChangePasswordCommand(1, new ChangePasswordRequest("old", "new")));

        await act.Should().ThrowAsync<TimeoutException>();
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private static List<string> ArrangeLiveSessionAndRecordSaves(HandlerMocks mocks)
    {
        var order = new List<string>();
        ArrangeUser(mocks, new TestIdentityUser { Id = 1 });
        mocks.RefreshSessions
            .Setup(x => x.GetUnrevokedByUserAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([CreateSession(1)]);
        mocks.RefreshSessions
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(1)
            .Callback(() => order.Add("revoke"));
        mocks.UnitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(1)
            .Callback(() => order.Add("save"));
        return order;
    }

    private static RefreshSession CreateSession(UserIdentifierType userId) =>
        RefreshSession.Create(
            userId,
            "token-" + userId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 1, 8, 0, 0, 0, DateTimeKind.Utc)).Value!;

    private static void ArrangeUser(HandlerMocks mocks, TestIdentityUser user) =>
        mocks.Repository
            .Setup(x => x.GetByIdAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);

    private sealed record HandlerMocks(
        Mock<IUnitOfWork> UnitOfWork,
        Mock<IRepository<TestIdentityUser, UserIdentifierType>> Repository,
        Mock<IPasswordHasher> PasswordHasher,
        Mock<IRefreshSessionStore> RefreshSessions,
        Mock<ILoginProtectionService> LoginProtection);

    private static (TestChangePasswordHandler Sut, HandlerMocks Mocks) CreateSut()
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        var repository = new Mock<IRepository<TestIdentityUser, UserIdentifierType>>();
        var passwordHasher = new Mock<IPasswordHasher>();

        unitOfWork.Setup(x => x.GetRepository<TestIdentityUser, UserIdentifierType>()).Returns(repository.Object);
        unitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        passwordHasher
            .Setup(x => x.VerifyPassword(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>()))
            .Returns(true);
        passwordHasher.Setup(x => x.HashPassword(It.IsAny<string>())).Returns((NewHash, NewSalt));

        var refreshSessions = new Mock<IRefreshSessionStore>();
        refreshSessions
            .Setup(x => x.GetUnrevokedByUserAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loginProtection = new Mock<ILoginProtectionService>();
        loginProtection
            .Setup(x => x.CheckLockoutAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        var sut = new TestChangePasswordHandler(
            unitOfWork.Object,
            passwordHasher.Object,
            refreshSessions.Object,
            loginProtection.Object);
        return (sut, new HandlerMocks(unitOfWork, repository, passwordHasher, refreshSessions, loginProtection));
    }
}

/// <summary>Concrete subclass standing in for an app's <c>ChangePasswordHandler</c>.</summary>
public sealed class TestChangePasswordHandler(
    IUnitOfWork unitOfWork,
    IPasswordHasher passwordHasher,
    IRefreshSessionStore refreshSessions,
    ILoginProtectionService loginProtection)
    : ChangePasswordHandlerBase<TestIdentityUser, TestChangePasswordCommand>(
        unitOfWork, passwordHasher, NullLogger.Instance, refreshSessions, loginProtection);
