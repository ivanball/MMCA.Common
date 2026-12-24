using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Tests.Auth.SignIn;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Application.Tests.Auth.Sessions;

/// <summary>
/// The access token's session claims travel in an <see cref="AccessTokenContext"/>, not in state armed on
/// a service. That tokens carry the right values on sign-in and refresh is covered by
/// <see cref="AuthTimeClaimTests"/> and <see cref="RefreshSessionManagementTests"/>.
/// </summary>
public sealed class AccessTokenContextTests
{
    private static readonly Guid SessionId = new(0x0F8FAD5B, 0xD9CB, 0x469F, 0xA1, 0x65, 0x70, 0x86, 0x77, 0x28, 0x95, 0x0E);

    [Fact]
    public void AFullContext_CarriesTheThreeClaims()
    {
        var context = new AccessTokenContext(
            SessionId, "Ada", AuthClaimTypes.MultiFactorMethodTotp, new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero));

        context.ToClaims().Select(claim => (claim.Type, claim.Value, claim.ValueType)).Should().Equal(
            (AuthClaimTypes.SessionId, "0f8fad5b-d9cb-469f-a165-70867728950e", ClaimValueTypes.String),
            (AuthClaimTypes.MultiFactor, AuthClaimTypes.MultiFactorMethodTotp, ClaimValueTypes.String),
            (AuthClaimTypes.AuthTime, "1798020000", ClaimValueTypes.Integer64));
    }

    [Fact]
    public void AContextWithNoFactorAndNoInstant_CarriesTheSessionOnly() =>
        new AccessTokenContext(SessionId, "Ada").ToClaims().Select(claim => claim.Type)
            .Should().Equal(AuthClaimTypes.SessionId);

    [Fact]
    public void TheSignInBase_ExposesNoTokenService_ToItsApps() =>
        typeof(AuthenticationServiceBase<>)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(property => property.PropertyType == typeof(ITokenService))
            .Should().BeEmpty("a token minted straight from it would silently lack sid, mfa and auth_time");

    [Fact]
    public async Task TheDisplayName_IsReadBeforeTheSessionOpens_AndReachesTheToken()
    {
        var harness = new SignInHarness<SignInTestUser>();
        harness.Arrange(new SignInTestUser { Id = 1 });
        harness.Sut.DisplayName = () => Task.FromResult("Ada Lovelace");

        (await harness.Sut.SignInWithPasskeyAsync(1)).IsSuccess.Should().BeTrue();

        harness.Sut.LastContext!.DisplayName.Should().Be("Ada Lovelace");
        harness.Sut.LastContext.MultiFactorMethod.Should().Be(AuthClaimTypes.MultiFactorMethodPasskey);
    }

    [Fact]
    public async Task ADisplayNameThatFails_LeavesNoSessionBehind()
    {
        var harness = new SignInHarness<SignInTestUser>();
        harness.Arrange(new SignInTestUser { Id = 1 });
        harness.Sut.DisplayName = () => throw new TimeoutException("the name lookup failed");

        var act = () => harness.Sut.SignInWithPasskeyAsync(1);

        await act.Should().ThrowAsync<TimeoutException>();
        harness.Sessions.Sessions.Should().BeEmpty("the user got no token, so no device may be listed as signed in");
    }
}
