using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Administration;
using Moq;

namespace MMCA.Common.Application.Tests.Auth.Administration;

/// <summary>
/// Pins the two roster queries on <see cref="UserSessionsAdministrationService"/> a consumer's user
/// list builds its "signed in" filter and column from. The filter carries the store's composable
/// query when the store can give one, else a bounded id list (failing above the bound); both are read
/// at the injected clock's now. The count delegates to one store query, and an empty count request
/// never reaches the store.
/// </summary>
public sealed class UserSessionsAdministrationServiceSignedInTests
{
    private const UserIdentifierType UserA = 42;
    private const UserIdentifierType UserB = 43;
    private const UserIdentifierType UserC = 44;

    private static readonly DateTimeOffset FixedNow = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<IRefreshSessionStore> _store = new(MockBehavior.Strict);
    private readonly FakeTimeProvider _time = new(FixedNow);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private UserSessionsAdministrationService CreateSut() => new(_store.Object, _time);

    // AUTH-201: same data source, the filter carries the store's query (one subquery in SQL).
    [Fact]
    public async Task GetSignedInFilterAsync_WhenTheStoreComposes_CarriesItsQuery_AndReadsNoIdList()
    {
        var composable = new[] { UserA, UserB }.AsQueryable();
        _store
            .Setup(s => s.QueryUserIdsWithLiveSessions(typeof(Account), FixedNow.UtcDateTime))
            .Returns(composable);

        var signedIn = await CreateSut().GetSignedInFilterAsync<Account>(signedIn: true, Ct);
        var signedOut = await CreateSut().GetSignedInFilterAsync<Account>(signedIn: false, Ct);

        Ids(signedIn.Value!).Should().Equal(UserA, UserB);
        Ids(signedOut.Value!).Should().Equal(UserC);
        _store.Verify(
            s => s.GetUserIdsWithLiveSessionsAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a composable query never ships the signed-in ids to the server");
    }

    // AUTH-201: split data sources, the filter carries a bounded id list read at the injected now.
    [Fact]
    public async Task GetSignedInFilterAsync_AcrossDataSources_CarriesABoundedIdListReadAtTheInjectedNow()
    {
        _time.Advance(TimeSpan.FromHours(3));
        var now = FixedNow.UtcDateTime.AddHours(3);
        _store.Setup(s => s.QueryUserIdsWithLiveSessions(typeof(Account), now)).Returns((IQueryable<UserIdentifierType>?)null);
        _store
            .Setup(s => s.GetUserIdsWithLiveSessionsAsync(now, UserSessionsAdministrationService.MaxSignedInUsersAcrossDataSources + 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([UserB]);

        var signedIn = await CreateSut().GetSignedInFilterAsync<Account>(signedIn: true, Ct);
        var signedOut = await CreateSut().GetSignedInFilterAsync<Account>(signedIn: false, Ct);

        Ids(signedIn.Value!).Should().Equal(UserB);
        Ids(signedOut.Value!).Should().Equal(UserA, UserC);
    }

    [Fact]
    public async Task GetSignedInFilterAsync_AcrossDataSources_AboveTheBound_FailsRatherThanFilterFromACutList()
    {
        _store.Setup(s => s.QueryUserIdsWithLiveSessions(typeof(Account), It.IsAny<DateTime>())).Returns((IQueryable<UserIdentifierType>?)null);
        _store
            .Setup(s => s.GetUserIdsWithLiveSessionsAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. Enumerable.Range(1, UserSessionsAdministrationService.MaxSignedInUsersAcrossDataSources + 1)]);

        var result = await CreateSut().GetSignedInFilterAsync<Account>(signedIn: true, Ct);

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be(UserSessionsAdministrationService.SignedInFilterTooLargeCode);
    }

    [Fact]
    public async Task GetSignedInFilterAsync_AcrossDataSources_WithNobodySignedIn_MatchesNobodyAsSignedIn()
    {
        _store.Setup(s => s.QueryUserIdsWithLiveSessions(typeof(Account), It.IsAny<DateTime>())).Returns((IQueryable<UserIdentifierType>?)null);
        _store
            .Setup(s => s.GetUserIdsWithLiveSessionsAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await CreateSut().GetSignedInFilterAsync<Account>(signedIn: true, Ct);

        result.IsSuccess.Should().BeTrue();
        Ids(result.Value!).Should().BeEmpty();
    }

    [Fact]
    public async Task CountLiveSessionsAsync_ReturnsTheStoresCountsPerUser()
    {
        _store
            .Setup(s => s.CountLiveSessionsByUserAsync(
                It.IsAny<IReadOnlyCollection<UserIdentifierType>>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<UserIdentifierType, int> { [UserA] = 2, [UserB] = 1 });

        var result = await CreateSut().CountLiveSessionsAsync([UserA, UserB, UserC], Ct);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeEquivalentTo(new Dictionary<UserIdentifierType, int> { [UserA] = 2, [UserB] = 1 });
        result.Value!.Should().NotContainKey(UserC, "a requested user with no live session is absent, not a zero entry");
    }

    [Fact]
    public async Task CountLiveSessionsAsync_PassesTheRequestedUsersAndTheClocksNowToTheStore()
    {
        _store
            .Setup(s => s.CountLiveSessionsByUserAsync(
                It.IsAny<IReadOnlyCollection<UserIdentifierType>>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<UserIdentifierType, int>());

        await CreateSut().CountLiveSessionsAsync([UserA, UserB], Ct);

        _store.Verify(
            s => s.CountLiveSessionsByUserAsync(
                It.Is<IReadOnlyCollection<UserIdentifierType>>(ids => ids.Order().SequenceEqual(new[] { UserA, UserB })),
                FixedNow.UtcDateTime,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "one grouped store query for the whole page, never one per user");
    }

    [Fact]
    public async Task CountLiveSessionsAsync_WithNoUsers_ReturnsEmptyWithoutQueryingTheStore()
    {
        // The strict mock has no setup, so any store call throws.
        var result = await CreateSut().CountLiveSessionsAsync([], Ct);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeEmpty();
        _store.VerifyNoOtherCalls();
    }

    private static readonly Account[] Roster = [new() { Id = UserA }, new() { Id = UserB }, new() { Id = UserC }];

    private static UserIdentifierType[] Ids(System.Linq.Expressions.Expression<Func<Account, bool>> filter) =>
        [.. Roster.AsQueryable().Where(filter).Select(a => a.Id).Order()];

    /// <summary>A minimal user entity the filter is built for.</summary>
    public sealed class Account : MMCA.Common.Domain.Entities.BaseEntity<UserIdentifierType>;
}
