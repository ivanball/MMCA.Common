using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Auth.Sessions;

/// <summary>
/// The "signed in" instant of the two device lists, the account holder's own
/// (<see cref="AuthSessionIssuer.ListActiveAsync"/>) and the administrator's
/// (<see cref="UserSessionsAdministrationService.GetSessionsAsync"/>): when the device signed in, however
/// often it has renewed since. A renewal opens a new row, so the live row's own instant is only the
/// last renewal.
/// </summary>
public sealed class AuthSessionIssuerSignInStartTests
{
    private const UserIdentifierType UserId = 1;
    private const UserIdentifierType OtherUserId = 2;

    private static readonly DateTimeOffset Start = new(2026, 11, 7, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(DeviceList.Own)]
    [InlineData(DeviceList.Administrator)]
    public async Task ADeviceThatRenewed_ShowsWhenItSignedIn(DeviceList list)
    {
        var harness = new Harness();
        var token = await harness.SignInAsync(UserId);
        for (var renewal = 0; renewal < 5; renewal++)
        {
            harness.Clock.Advance(TimeSpan.FromHours(6));
            token = await harness.RotateAsync(UserId, token);
        }

        var device = (await harness.ReadAsync(list, UserId)).Should().ContainSingle().Subject;

        device.CreatedAt.Should().Be(Start.UtcDateTime, "the renewals did not sign the device in again");
        device.SessionId.Should().Be(harness.Store.Sessions[^1].Id, "the listed session stays the live one, which signing the device out names");
        device.ExpiresAt.Should().Be(harness.Store.Sessions[^1].ExpiresAt, "the expiry stays the live row's");
    }

    [Theory]
    [InlineData(DeviceList.Own)]
    [InlineData(DeviceList.Administrator)]
    public async Task EachDevice_ShowsItsOwnSignIn(DeviceList list)
    {
        var harness = new Harness();
        var phone = await harness.SignInAsync(UserId);
        harness.Clock.Advance(TimeSpan.FromHours(1));
        await harness.SignInAsync(OtherUserId);
        harness.Clock.Advance(TimeSpan.FromHours(1));
        var laptop = await harness.SignInAsync(UserId);
        harness.Clock.Advance(TimeSpan.FromHours(1));
        await harness.RotateAsync(UserId, laptop);
        harness.Clock.Advance(TimeSpan.FromHours(1));
        await harness.RotateAsync(UserId, phone);

        var devices = await harness.ReadAsync(list, UserId);

        devices.Select(d => d.CreatedAt).Should().BeEquivalentTo(
            [Start.UtcDateTime, Start.UtcDateTime.AddHours(2)],
            "the phone signed in first and the laptop two hours later, whichever renewed last");
    }

    // The sign-in history is cut at the newest sign-ins, and the oldest device is the one it drops.
    [Theory]
    [InlineData(DeviceList.Own)]
    [InlineData(DeviceList.Administrator)]
    public async Task ADeviceOlderThanManyLaterSignIns_StillShowsWhenItSignedIn(DeviceList list)
    {
        var harness = new Harness();
        var token = await harness.SignInAsync(UserId);
        for (var i = 0; i < 60; i++)
        {
            harness.SeedEndedSignIn(UserId, string.Create(CultureInfo.InvariantCulture, $"ended-{i}"), Start.UtcDateTime.AddMinutes(i + 1));
        }

        harness.Clock.Advance(TimeSpan.FromHours(6));
        await harness.RotateAsync(UserId, token);

        var device = (await harness.ReadAsync(list, UserId)).Should().ContainSingle("the later sign-ins all ended").Subject;

        device.CreatedAt.Should().Be(Start.UtcDateTime);
    }

    // The retention sweep removes old rows, the first of a long-lived sign-in included.
    [Theory]
    [InlineData(DeviceList.Own)]
    [InlineData(DeviceList.Administrator)]
    public async Task ADeviceWhoseFirstRowsWereRemoved_ShowsTheOldestRowKept(DeviceList list)
    {
        var harness = new Harness();
        var chain = Chain(rows: 4);
        harness.Store.Seed(chain[1]);
        harness.Store.Seed(chain[2]);
        harness.Store.Seed(chain[3]);
        harness.Clock.Advance(TimeSpan.FromHours(4));

        var device = (await harness.ReadAsync(list, UserId)).Should().ContainSingle().Subject;

        device.CreatedAt.Should().Be(chain[1].CreatedAt);
    }

    // -- Controls --
    [Theory]
    [InlineData(DeviceList.Own)]
    [InlineData(DeviceList.Administrator)]
    public async Task ADeviceThatNeverRenewed_ShowsItsOnlyRow(DeviceList list)
    {
        var harness = new Harness();
        await harness.SignInAsync(UserId);
        harness.Clock.Advance(TimeSpan.FromHours(1));

        var device = (await harness.ReadAsync(list, UserId)).Should().ContainSingle().Subject;

        device.CreatedAt.Should().Be(Start.UtcDateTime);
    }

    [Theory]
    [InlineData(DeviceList.Own)]
    [InlineData(DeviceList.Administrator)]
    public async Task ARowThatNamesNoSignIn_ShowsItsOwnInstant(DeviceList list)
    {
        var harness = new Harness();
        var older = SessionWithoutSignIn("older", Start.UtcDateTime.AddDays(-2));
        var newer = SessionWithoutSignIn("newer", Start.UtcDateTime.AddDays(-1));
        harness.Store.Seed(older);
        harness.Store.Seed(newer);

        var devices = await harness.ReadAsync(list, UserId);

        devices.Should().HaveCount(2);
        devices.Single(d => d.SessionId == older.Id).CreatedAt.Should().Be(older.CreatedAt);
        devices.Single(d => d.SessionId == newer.Id).CreatedAt.Should().Be(
            newer.CreatedAt, "two rows that name no sign-in are two devices, never one");
    }

    /// <summary>Which of the two device lists a test reads.</summary>
    public enum DeviceList
    {
        /// <summary>The account holder's own list.</summary>
        Own = 0,

        /// <summary>The administrator's list of another account's devices.</summary>
        Administrator = 1,
    }

    /// <summary>One sign-in of <paramref name="rows"/> sessions, each rotated into the next an hour later.</summary>
    private static List<RefreshSession> Chain(int rows)
    {
        var start = Start.UtcDateTime;
        List<RefreshSession> chain = [RefreshSession.Create(UserId, "row-0", start, start.AddDays(7)).Value!];
        for (var i = 1; i < rows; i++)
        {
            var renewedAt = start.AddHours(i);
            var token = string.Create(CultureInfo.InvariantCulture, $"row-{i}");
            var successor = chain[^1].CreateSuccessor(token, renewedAt, renewedAt.AddDays(7)).Value!;
            chain[^1].Revoke(renewedAt, RefreshSession.ReasonRotated, successor.TokenHash);
            chain.Add(successor);
        }

        return chain;
    }

    private static RefreshSession SessionWithoutSignIn(string token, DateTime createdAt) =>
        new()
        {
            UserId = UserId,
            TokenHash = RefreshSession.HashToken(token),
            CreatedAt = createdAt,
            ExpiresAt = createdAt.AddDays(7),
        };

    private sealed class Harness
    {
        private readonly AuthSessionIssuer _issuer;
        private readonly UserSessionsAdministrationService _administration;
        private int _minted;

        public Harness()
        {
            var tokenService = new Mock<ITokenService>();
            tokenService
                .Setup(t => t.GenerateRefreshToken())
                .Returns(() => string.Create(CultureInfo.InvariantCulture, $"refresh-{++_minted}"));
            _issuer = new AuthSessionIssuer(tokenService.Object, Store, Options.Create(new RefreshSessionSettings()), Clock);
            _administration = new UserSessionsAdministrationService(Store, Clock);
        }

        public FakeTimeProvider Clock { get; } = new(Start);

        public InMemoryRefreshSessionStore Store { get; } = new();

        public async Task<string> SignInAsync(UserIdentifierType userId)
        {
            var issued = await _issuer.IssueAsync(userId, (_, _) => "access", null, null, CancellationToken.None);
            return issued.Value.RefreshToken;
        }

        public async Task<string> RotateAsync(UserIdentifierType userId, string refreshToken)
        {
            var rotated = await _issuer.RotateAsync(userId, refreshToken, _ => "access", null, null, CancellationToken.None);
            rotated.IsSuccess.Should().BeTrue();
            return rotated.Value.RefreshToken;
        }

        public void SeedEndedSignIn(UserIdentifierType userId, string token, DateTime createdAt)
        {
            var session = RefreshSession.Create(userId, token, createdAt, createdAt.AddDays(7)).Value!;
            session.Revoke(createdAt.AddSeconds(30), RefreshSession.ReasonSignedOut);
            Store.Seed(session);
        }

        public async Task<IReadOnlyList<RefreshSessionSummaryResponse>> ReadAsync(DeviceList list, UserIdentifierType userId)
        {
            if (list == DeviceList.Own)
            {
                return await _issuer.ListActiveAsync(userId, null, CancellationToken.None);
            }

            var result = await _administration.GetSessionsAsync(userId, CancellationToken.None);
            return result.Value!;
        }
    }
}
