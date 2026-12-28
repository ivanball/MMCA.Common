using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Domain.Auth;
using Moq;

namespace MMCA.Common.Application.Tests.Auth.Administration;

/// <summary>
/// <see cref="UserSessionsAdministrationService.SignOutEverywhereAsync"/>: every unrevoked refresh session
/// of the user is revoked at the service's clock and saved, and nobody else's is asked for.
/// </summary>
public sealed class UserSessionsAdministrationServiceSignOutTests
{
    private const UserIdentifierType UserId = 42;

    private static readonly DateTimeOffset Now = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);

    private readonly Mock<IRefreshSessionStore> _store = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SignOutEverywhereAsync_RevokesEveryUnrevokedSessionAtTheServicesClock_BeforeItSaves()
    {
        RefreshSession[] sessions = [Session("phone", expiresInDays: 30), Session("laptop", expiresInDays: 3), Session("expired", expiresInDays: -1)];
        _store.Setup(s => s.GetUnrevokedByUserAsync(UserId, It.IsAny<CancellationToken>())).ReturnsAsync(sessions);
        var revokedAtSave = -1;
        _store
            .Setup(s => s.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => revokedAtSave = sessions.Count(session => session.IsRevoked))
            .ReturnsAsync(sessions.Length);

        await CreateSut().SignOutEverywhereAsync(UserId, Ct);

        sessions.Should().OnlyContain(session => session.IsRevoked && session.RevokedAt == Now.UtcDateTime);
        revokedAtSave.Should().Be(3, "what is revoked after the save is not saved");
        _store.Verify(s => s.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.GetUnrevokedByUserAsync(It.Is<UserIdentifierType>(id => id != UserId), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SignOutEverywhereAsync_WithNothingToRevoke_Completes()
    {
        _store.Setup(s => s.GetUnrevokedByUserAsync(UserId, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<RefreshSession>());

        var act = () => CreateSut().SignOutEverywhereAsync(UserId, Ct);

        await act.Should().NotThrowAsync();
    }

    private static RefreshSession Session(string token, int expiresInDays) =>
        RefreshSession.Create(UserId, token, Now.UtcDateTime.AddDays(-10), Now.UtcDateTime.AddDays(expiresInDays)).Value!;

    private UserSessionsAdministrationService CreateSut() => new(_store.Object, new FakeTimeProvider(Now));
}
