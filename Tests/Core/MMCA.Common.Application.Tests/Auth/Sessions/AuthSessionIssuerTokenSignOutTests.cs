using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Auth.Sessions;

/// <summary>
/// <see cref="AuthSessionIssuer.SignOutByRefreshTokenAsync"/> (UI-502): the anonymous sign-out by
/// refresh token alone. The token is the only proof, so only the live session it names is revoked and
/// every miss is a no-op, never the fall-back to all sessions that <see cref="AuthSessionIssuer.SignOutAsync"/> makes.
/// </summary>
public sealed class AuthSessionIssuerTokenSignOutTests
{
    private const UserIdentifierType UserId = 1;
    private const UserIdentifierType OtherUserId = 2;

    private static readonly DateTimeOffset Start = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly InMemoryRefreshSessionStore _store = new();
    private readonly AuthSessionIssuer _sut;
    private int _minted;

    public AuthSessionIssuerTokenSignOutTests()
    {
        var tokenService = new Mock<ITokenService>();
        tokenService.Setup(t => t.GenerateRefreshToken()).Returns(() => string.Create(CultureInfo.InvariantCulture, $"refresh-{++_minted}"));
        _sut = new AuthSessionIssuer(tokenService.Object, _store, Options.Create(new RefreshSessionSettings()), _clock);
    }

    [Fact]
    public async Task ALiveMatchingToken_RevokesThatSessionOnly()
    {
        var token = await SignInAsync(UserId);
        var sameUsersOtherDevice = await SignInAsync(UserId);
        await SignInAsync(OtherUserId);

        await _sut.SignOutByRefreshTokenAsync(token, CancellationToken.None);

        SessionOf(token).IsRevoked.Should().BeTrue();
        SessionOf(token).ReasonRevoked.Should().Be(RefreshSession.ReasonSignedOut);
        SessionOf(sameUsersOtherDevice).IsRevoked.Should().BeFalse("the user's other devices stay signed in");
        _store.Sessions.Count(s => s.IsRevoked).Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("refresh-never-issued")]
    public async Task AnEmptyOrUnknownToken_RevokesNothing(string? token)
    {
        await SignInAsync(UserId);
        await SignInAsync(OtherUserId);

        await _sut.SignOutByRefreshTokenAsync(token, CancellationToken.None);

        _store.Sessions.Should().OnlyContain(s => !s.IsRevoked, "a token that names no live session proves nothing");
    }

    [Fact]
    public async Task AnAlreadyRevokedToken_IsANoOp_AndRevokesNothingElse()
    {
        var token = await SignInAsync(UserId);
        var otherDevice = await SignInAsync(UserId);
        await _sut.SignOutByRefreshTokenAsync(token, CancellationToken.None);
        var revokedAt = SessionOf(token).RevokedAt;
        _clock.Advance(TimeSpan.FromMinutes(5));

        await _sut.SignOutByRefreshTokenAsync(token, CancellationToken.None);

        SessionOf(token).RevokedAt.Should().Be(revokedAt, "the first revocation stands");
        SessionOf(otherDevice).IsRevoked.Should().BeFalse("a replayed token is never a reason to revoke the family here");
    }

    [Fact]
    public async Task AnExpiredToken_IsANoOp()
    {
        var token = await SignInAsync(UserId);
        _clock.Advance(TimeSpan.FromDays(30));

        await _sut.SignOutByRefreshTokenAsync(token, CancellationToken.None);

        SessionOf(token).IsRevoked.Should().BeFalse();
    }

    private async Task<string> SignInAsync(UserIdentifierType userId)
    {
        var issued = await _sut.IssueAsync(userId, (_, _) => "access", "203.0.113.7", "Firefox", CancellationToken.None);
        return issued.Value.RefreshToken;
    }

    private RefreshSession SessionOf(string refreshToken) =>
        _store.Sessions.Single(s => s.TokenHash == RefreshSession.HashToken(refreshToken));
}
