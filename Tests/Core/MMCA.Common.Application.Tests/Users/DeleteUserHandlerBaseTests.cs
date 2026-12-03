using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.SoftDeletedUsers;
using MMCA.Common.Application.Auth.ViewAs;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.Users.UseCases.DeleteUser;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Users;

/// <summary>
/// Exercises the shared account-erasure workflow: the owner-or-privileged-role gate, the
/// delete-then-anonymize-then-save ordering, the app tail hook, the refresh-session erasure, the
/// shared soft-deleted marker write (ADR-047), and the post-commit queue.
/// </summary>
public sealed class DeleteUserHandlerBaseTests
{
    private const string PrivilegedRole = "Manager";
    private const string SessionIp = "203.0.113.7";
    private const string SessionUserAgent = "Mozilla/5.0 (test)";

    private static readonly DateTimeOffset SessionNow = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task HandleAsync_WhenCallerIsNeitherOwnerNorPrivileged_ReturnsForbiddenWithoutFetching()
    {
        var (sut, mocks) = CreateSut();

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 2, "Member"));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Code == "User.DeleteForbidden"
            && e.Type == ErrorType.Forbidden
            && e.Source == nameof(TestDeleteUserHandler)
            && e.Target == "UserId");
        mocks.Repository.Verify(
            x => x.GetByIdAsync(It.IsAny<UserIdentifierType>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenCallerHoldsPrivilegedRole_ErasesAnotherAccount()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestHidingDeleteUser { Id = 1 };
        ArrangeUser(mocks, user);

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 2, PrivilegedRole));

        result.IsSuccess.Should().BeTrue();
        user.IsDeleted.Should().BeTrue();
        user.AnonymizeCalled.Should().BeTrue();
    }

    [Fact]
    public async Task HandleAsync_WhenUserMissing_ReturnsNotFoundWithoutSaving()
    {
        var (sut, mocks) = CreateSut();
        mocks.Repository
            .Setup(x => x.GetByIdAsync(404, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TestHidingDeleteUser?)null);

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 404, CurrentUserId: 404, null));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e =>
            e.Type == ErrorType.NotFound && e.Target == nameof(TestHidingDeleteUser));
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_CallsTheAggregatesOwnDeleteEvenWhenItHidesTheBaseMethod()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestHidingDeleteUser { Id = 1 };
        user.UpdateRefreshToken("outstanding", DateTime.UtcNow.AddDays(1));
        ArrangeUser(mocks, user);

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue();
        user.HidingDeleteCalled.Should().BeTrue(
            "IErasableUser re-maps the interface onto the aggregate's own hiding Delete()");
        user.RevokeCalled.Should().BeTrue("the app couples refresh-token revocation to deletion");
    }

    [Fact]
    public async Task HandleAsync_WhenAlreadyDeleted_ReturnsAlreadyDeletedBeforeRunningTheAppTail()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestHidingDeleteUser { Id = 1 };
        user.Delete();
        ArrangeUser(mocks, user);

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsFailure.Should().BeTrue();
        sut.TailInvocations.Should().Be(0, "an already-deleted account fails on its own error, not a cascaded one");
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_WhenAppTailFails_AbortsBeforeAnonymizingOrSaving()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestHidingDeleteUser { Id = 1 };
        ArrangeUser(mocks, user);
        sut.TailResult = Result.Failure(Error.Invariant("Customer.AlreadyDeleted", "Linked profile already deleted."));

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "Customer.AlreadyDeleted");
        user.AnonymizeCalled.Should().BeFalse();
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_RunsTheAppTailBeforeAnonymizeSoItStillSeesPersonalData()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestHidingDeleteUser { Id = 1 };
        ArrangeUser(mocks, user);

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue();
        sut.TailSawAnonymizedUser.Should().BeFalse();
        sut.TailSawDeletedUser.Should().BeTrue("the tail runs after the soft-delete and before the erasure");
    }

    [Fact]
    public async Task HandleAsync_WhenAnonymizeFails_DoesNotSave()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestHidingDeleteUser { Id = 1 };
        ArrangeUser(mocks, user);
        sut.OnTail = () => user.ForcedFailure = Error.Invariant("User.Anonymize.Invalid", "Placeholder email invalid.");

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle(e => e.Code == "User.Anonymize.Invalid");
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleAsync_RunsPostCommitActionsInOrderOnlyAfterTheSave()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestHidingDeleteUser { Id = 1 };
        ArrangeUser(mocks, user);

        var trace = new List<string>();
        mocks.UnitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(1)
            .Callback(() => trace.Add("save"));
        sut.PostCommitActions =
        [
            _ => TraceAsync(trace, "marker"),
            _ => TraceAsync(trace, "blob"),
        ];

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue();
        trace.Should().Equal("save", "marker", "blob");
    }

    [Fact]
    public async Task HandleAsync_WritesTheSoftDeletedMarkerExactlyOnceAndOnlyAfterTheSave()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestHidingDeleteUser { Id = 1 };
        ArrangeUser(mocks, user);

        var trace = new List<string>();
        mocks.UnitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(1)
            .Callback(() => trace.Add("save"));
        mocks.Cache
            .Setup(x => x.SetAsync(
                SoftDeletedUserCache.KeyFor(1),
                true,
                (TimeSpan?)SoftDeletedUserCache.MarkerDuration,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => trace.Add("marker"));

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue();
        trace.Should().Equal("save", "marker");
        mocks.Cache.Verify(
            x => x.SetAsync(
                SoftDeletedUserCache.KeyFor(1),
                true,
                (TimeSpan?)SoftDeletedUserCache.MarkerDuration,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // A token minted under a raised lifetime is accepted until its expiry plus the bearer skew, so the
    // marker has to outlive that; the fixed 20 minutes would lapse with the token still valid.
    [Fact]
    public async Task HandleAsync_WithARaisedAccessTokenLifetime_WritesAMarkerCoveringIt()
    {
        var tokens = new Mock<ITokenService>();
        tokens.SetupGet(t => t.AccessTokenLifetime).Returns(TimeSpan.FromMinutes(60));
        var (sut, mocks) = CreateSut(tokenService: tokens.Object);
        var user = new TestHidingDeleteUser { Id = 1 };
        ArrangeUser(mocks, user);

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue();
        mocks.Cache.Verify(
            x => x.SetAsync(
                SoftDeletedUserCache.KeyFor(1),
                true,
                (TimeSpan?)TimeSpan.FromMinutes(65),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WritesTheSoftDeletedMarkerBeforeTheAppsPostCommitActions()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestHidingDeleteUser { Id = 1 };
        ArrangeUser(mocks, user);

        var trace = new List<string>();
        mocks.Cache
            .Setup(x => x.SetAsync(
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => trace.Add("marker"));
        sut.PostCommitActions =
        [
            _ => TraceAsync(trace, "blob"),
        ];

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue();
        trace.Should().Equal(
            "marker",
            "blob");
    }

    [Fact]
    public async Task HandleAsync_WhenTheMarkerWriteThrows_StillSucceedsAndLogsAWarning()
    {
        var (sut, mocks) = CreateSut();
        var user = new TestHidingDeleteUser { Id = 1 };
        ArrangeUser(mocks, user);

        mocks.Cache
            .Setup(x => x.SetAsync(
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cache unreachable"));

        var ran = false;
        sut.PostCommitActions =
        [
            _ =>
            {
                ran = true;
                return Task.CompletedTask;
            },
        ];

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue("the erasure is already committed, so the marker is best effort");
        ran.Should().BeTrue("a marker fault must not skip the app's post-commit tail");
        mocks.Logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.Is<EventId>(e => e.Name == "SoftDeletedMarkerFailed"),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<InvalidOperationException>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WhenTheErasureFails_NeverTouchesTheCache()
    {
        var (sut, mocks) = CreateSut();
        mocks.Repository
            .Setup(x => x.GetByIdAsync(404, It.IsAny<CancellationToken>()))
            .ReturnsAsync((TestHidingDeleteUser?)null);

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 404, CurrentUserId: 404, null));

        result.IsFailure.Should().BeTrue();
        mocks.Cache.Verify(
            x => x.SetAsync(
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HandleAsync_RevokesTheErasedUsersUnrevokedSessionsAndAnonymizesAllOfThem_LeavingOtherUsersAlone()
    {
        var clock = new FakeTimeProvider(SessionNow);
        var store = new InMemoryRefreshSessionStore();
        var active = SeedSession(store, userId: 1, "u-active", SessionNow.UtcDateTime.AddHours(-1), SessionNow.UtcDateTime.AddDays(6));
        var expired = SeedSession(store, userId: 1, "u-expired", SessionNow.UtcDateTime.AddDays(-10), SessionNow.UtcDateTime.AddDays(-3));
        var revoked = SeedSession(store, userId: 1, "u-revoked", SessionNow.UtcDateTime.AddDays(-2), SessionNow.UtcDateTime.AddDays(5));
        revoked.Revoke(SessionNow.UtcDateTime.AddDays(-1), RefreshSession.ReasonSignedOut);
        var otherUsers = SeedSession(store, userId: 2, "v-active", SessionNow.UtcDateTime.AddHours(-2), SessionNow.UtcDateTime.AddDays(6));
        var (sut, mocks) = CreateSut(store, clock);
        ArrangeUser(mocks, new TestHidingDeleteUser { Id = 1 });

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue();
        foreach (var session in new[] { active, expired, revoked })
        {
            session.IpAddress.Should().BeNull("every row of the erased user is anonymized, revoked ones included");
            session.UserAgent.Should().BeNull("every row of the erased user is anonymized, revoked ones included");
            session.IsRevoked.Should().BeTrue();
        }

        active.ReasonRevoked.Should().Be(RefreshSession.ReasonAccountDeleted);
        active.RevokedAt.Should().Be(SessionNow.UtcDateTime);
        expired.ReasonRevoked.Should().Be(RefreshSession.ReasonAccountDeleted, "an expired row is still un-revoked");
        revoked.ReasonRevoked.Should().Be(RefreshSession.ReasonSignedOut, "an already-revoked row keeps its own revocation");

        otherUsers.IsRevoked.Should().BeFalse("another user's session is not part of this erasure");
        otherUsers.IpAddress.Should().Be(SessionIp);
        otherUsers.UserAgent.Should().Be(SessionUserAgent);
    }

    [Fact]
    public async Task HandleAsync_ErasesTheSessionsBeforeTheUnitOfWorkSave()
    {
        var store = new InMemoryRefreshSessionStore();
        var active = SeedSession(store, userId: 1, "u-active", SessionNow.UtcDateTime.AddHours(-1), SessionNow.UtcDateTime.AddDays(6));
        var (sut, mocks) = CreateSut(store, new FakeTimeProvider(SessionNow));
        ArrangeUser(mocks, new TestHidingDeleteUser { Id = 1 });
        (bool Revoked, string? IpAddress)? atSave = null;
        mocks.UnitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(1)
            .Callback(() => atSave = (active.IsRevoked, active.IpAddress));

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue();
        atSave.Should().Be((true, (string?)null), "the session changes commit with the erasure in the same save");
    }

    [Fact]
    public async Task HandleAsync_WithNoRefreshSessionsForTheAccount_StillErasesTheAccount()
    {
        // MOD-201: the store is required now, so the "no store" case is an account with no sessions.
        var (sut, mocks) = CreateSut(refreshSessions: new InMemoryRefreshSessionStore());
        var user = new TestHidingDeleteUser { Id = 1 };
        ArrangeUser(mocks, user);

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue();
        user.AnonymizeCalled.Should().BeTrue();
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleAsync_WithASchedulerForwarded_SchedulesThePushInstallationCleanupBeforeTheSave()
    {
        var scheduler = new Mock<IInternalCommandScheduler>();
        var trace = new List<string>();
        scheduler
            .Setup(x => x.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(Guid.NewGuid()))
            .Callback(() => trace.Add("schedule"));
        var (sut, mocks) = CreateSut(internalCommandScheduler: scheduler.Object);
        ArrangeUser(mocks, new TestHidingDeleteUser { Id = 1 });
        mocks.UnitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(1)
            .Callback(() => trace.Add("save"));

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue();
        scheduler.Verify(
            x => x.ScheduleAsync(
                It.Is<IInternalCommand>(c => c is DeleteUserPushInstallationsInternalCommand && ((DeleteUserPushInstallationsInternalCommand)c).UserId == 1),
                It.IsAny<DateTimeOffset?>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        trace.Should().Equal(["schedule", "save"], "the row commits with the erasure in the same unit of work (ADR-114)");
    }

    [Fact]
    public async Task HandleAsync_WhenThePushCleanupCannotBeScheduled_FailsWithoutSaving()
    {
        var scheduler = new Mock<IInternalCommandScheduler>();
        scheduler
            .Setup(x => x.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<Guid>(Error.Validation("InternalCommands.ScheduleFailed", "no row")));
        var (sut, mocks) = CreateSut(internalCommandScheduler: scheduler.Object);
        ArrangeUser(mocks, new TestHidingDeleteUser { Id = 1 });

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsFailure.Should().BeTrue("a partial erasure reported as a success is worse than a retryable failure");
        result.Errors.Should().ContainSingle(e => e.Code == "InternalCommands.ScheduleFailed");
        mocks.UnitOfWork.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // Spec A assertion 3 (erasure half): erasing either party blanks that party's display snapshot on
    // every grant naming it, in the same unit of work as the rest of the erasure.
    [Fact]
    public async Task HandleAsync_BlanksTheErasedUsersViewAsDisplays_AsStaffAndAsViewed_BeforeTheSave()
    {
        var grants = new InMemoryViewAsGrantStore();
        var asViewed = SeedGrant(grants, staffUserId: 7, targetUserId: 1, "staff@example.com", "erased@example.com");
        var asStaff = SeedGrant(grants, staffUserId: 1, targetUserId: 8, "erased@example.com", "other@example.com");
        var unrelated = SeedGrant(grants, staffUserId: 7, targetUserId: 9, "staff@example.com", "third@example.com");
        var (sut, mocks) = CreateSut(viewAsGrants: grants);
        ArrangeUser(mocks, new TestHidingDeleteUser { Id = 1 });
        (string? Target, string? Staff)? atSave = null;
        mocks.UnitOfWork
            .Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(1)
            .Callback(() => atSave = (asViewed.TargetDisplay, asStaff.StaffDisplay));

        Result result = await sut.HandleAsync(new TestDeleteUserCommand(UserId: 1, CurrentUserId: 1, null));

        result.IsSuccess.Should().BeTrue();
        atSave.Should().Be(((string?)null, (string?)null), "the blanking commits with the erasure in the same save");
        asViewed.StaffDisplay.Should().Be("staff@example.com", "the other party keeps its snapshot");
        asStaff.TargetDisplay.Should().Be("other@example.com");
        unrelated.StaffDisplay.Should().Be("staff@example.com");
        unrelated.TargetDisplay.Should().Be("third@example.com");
        grants.Grants.Should().HaveCount(3, "the access stays on record; only the email goes");
    }

    private static ViewAsGrant SeedGrant(
        InMemoryViewAsGrantStore store,
        UserIdentifierType staffUserId,
        UserIdentifierType targetUserId,
        string staffDisplay,
        string targetDisplay)
    {
        var grant = ViewAsGrant.Create(staffUserId, targetUserId, "Ticket 4411: schedule missing", SessionNow.UtcDateTime.AddDays(-1), TimeSpan.FromMinutes(15), staffDisplay, targetDisplay).Value!;
        store.Seed(grant);
        return grant;
    }

    private static RefreshSession SeedSession(
        InMemoryRefreshSessionStore store,
        UserIdentifierType userId,
        string token,
        DateTime createdAt,
        DateTime expiresAt)
    {
        var session = RefreshSession.Create(userId, token, createdAt, expiresAt, SessionIp, SessionUserAgent).Value!;
        store.Seed(session);
        return session;
    }

    private static Task TraceAsync(List<string> trace, string entry)
    {
        trace.Add(entry);
        return Task.CompletedTask;
    }

    private static void ArrangeUser(HandlerMocks mocks, TestHidingDeleteUser user) =>
        mocks.Repository
            .Setup(x => x.GetByIdAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);

    private sealed record HandlerMocks(
        Mock<IUnitOfWork> UnitOfWork,
        Mock<IRepository<TestHidingDeleteUser, UserIdentifierType>> Repository,
        Mock<ICacheService> Cache,
        Mock<ILogger> Logger);

    private static IInternalCommandScheduler SucceedingScheduler()
    {
        var scheduler = new Mock<IInternalCommandScheduler>();
        scheduler
            .Setup(x => x.ScheduleAsync(It.IsAny<IInternalCommand>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(Guid.NewGuid()));
        return scheduler.Object;
    }

    private static (TestDeleteUserHandler Sut, HandlerMocks Mocks) CreateSut(
        IRefreshSessionStore? refreshSessions = null,
        TimeProvider? timeProvider = null,
        IViewAsGrantStore? viewAsGrants = null,
        ITokenService? tokenService = null,
        IInternalCommandScheduler? internalCommandScheduler = null)
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        var repository = new Mock<IRepository<TestHidingDeleteUser, UserIdentifierType>>();
        var cache = new Mock<ICacheService>();
        var logger = new Mock<ILogger>();

        logger.Setup(x => x.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        // The marker writer confirms each write against the shared store (AUTH-104); this cache holds it.
        cache.Setup(c => c.GetFromSharedStoreAsync<bool?>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        unitOfWork.Setup(x => x.GetRepository<TestHidingDeleteUser, UserIdentifierType>()).Returns(repository.Object);
        unitOfWork.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var markerWriter = new SoftDeletedUserMarkerWriter(cache.Object, tokenService ?? Mock.Of<ITokenService>());
        var sut = new TestDeleteUserHandler(
            unitOfWork.Object,
            markerWriter,
            logger.Object,
            refreshSessions ?? new InMemoryRefreshSessionStore(),
            viewAsGrants ?? new InMemoryViewAsGrantStore(),
            internalCommandScheduler ?? SucceedingScheduler(),
            timeProvider);
        return (sut, new HandlerMocks(unitOfWork, repository, cache, logger));
    }
}

/// <summary>Concrete subclass standing in for an app's <c>DeleteUserHandler</c> plus its erasure tail.</summary>
public sealed class TestDeleteUserHandler(
    IUnitOfWork unitOfWork,
    ISoftDeletedUserMarkerWriter markerWriter,
    ILogger logger,
    IRefreshSessionStore refreshSessions,
    IViewAsGrantStore viewAsGrants,
    IInternalCommandScheduler internalCommandScheduler,
    TimeProvider? timeProvider = null)
    : DeleteUserHandlerBase<TestHidingDeleteUser, TestDeleteUserCommand>(unitOfWork, markerWriter, logger, refreshSessions, viewAsGrants, internalCommandScheduler, timeProvider)
{
    public int TailInvocations { get; private set; }

    public bool TailSawDeletedUser { get; private set; }

    public bool TailSawAnonymizedUser { get; private set; }

    public Result TailResult { get; set; } = Result.Success();

    public Action? OnTail { get; set; }

    public IReadOnlyList<Func<CancellationToken, Task>> PostCommitActions { get; set; } = [];

    protected override bool HasDeletePrivilege(string? currentUserRole) =>
        string.Equals(currentUserRole, "Manager", StringComparison.OrdinalIgnoreCase);

    protected override Task<Result> OnAfterSoftDeleteAsync(
        TestHidingDeleteUser user,
        TestDeleteUserCommand command,
        ICollection<Func<CancellationToken, Task>> afterCommit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(afterCommit);

        TailInvocations++;
        TailSawDeletedUser = user.IsDeleted;
        TailSawAnonymizedUser = user.AnonymizeCalled;
        OnTail?.Invoke();

        foreach (var action in PostCommitActions)
        {
            afterCommit.Add(action);
        }

        return Task.FromResult(TailResult);
    }
}
