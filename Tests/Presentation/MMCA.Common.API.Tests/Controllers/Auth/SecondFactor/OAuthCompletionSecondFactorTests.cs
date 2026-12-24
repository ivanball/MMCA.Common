using AwesomeAssertions;
using MMCA.Common.API.Controllers;
using MMCA.Common.Application.Auth.SignInLinks;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.API.Tests.Controllers.Auth.SecondFactor;

/// <summary>
/// The completion half of an external sign-in to an account with a second factor
/// (<see cref="OAuthControllerBase.CompleteAsync"/>): a refusal that is exactly "a second factor is
/// required" goes to the completion page like a success, and nothing about the account or the identity
/// travels in the address. Every other refusal still goes back with its error code.
/// </summary>
public sealed class OAuthCompletionSecondFactorTests : IDisposable
{
    private readonly ExternalSecondFactorHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task ASecondFactorIsRequired_TheRedirectIsShapedLikeASuccess()
    {
        var waiting = await _harness.CompleteAsync();
        _harness.Answer = _ => Task.FromResult(Result.Success(_harness.TokenPair));
        var signedIn = await _harness.CompleteAsync();

        waiting.Should().StartWith($"{ExternalSecondFactorHarness.UIBaseUrl}/auth/oauth-complete?");
        ExternalSecondFactorHarness.QueryOf(waiting).Keys.Should().BeEquivalentTo(
            ExternalSecondFactorHarness.QueryOf(signedIn).Keys,
            "the address bar gets nothing that a sign-in without a second factor does not put there");
        ExternalSecondFactorHarness.QueryOf(waiting)["code"].Should().MatchRegex("^[0-9A-F]{64}$");
        ExternalSecondFactorHarness.QueryOf(waiting)["state"].Should().Be("client-state");
    }

    [Fact]
    public async Task ASecondFactorIsRequired_TheRedirectCarriesNothingOfTheIdentity()
    {
        var redirect = await _harness.CompleteAsync();

        ExternalSecondFactorHarness.QueryOf(redirect).Should().ContainKey("code");
        Uri.UnescapeDataString(redirect).Should()
            .NotContain(ExternalSecondFactorHarness.Email)
            .And.NotContain(ExternalSecondFactorHarness.ProviderKey)
            .And.NotContain("Lovelace")
            .And.NotContainEquivalentOf("TwoFactor");
    }

    [Fact]
    public async Task ASecondFactorIsRequired_OnANativeHead_GoesToTheNativeAddressWithTheCode()
    {
        var redirect = await _harness.CompleteAsync(
            ExternalSecondFactorHarness.NativeReturnUrl, ExternalSecondFactorHarness.Challenge);

        redirect.Should().StartWith(ExternalSecondFactorHarness.NativeReturnUrl);
        ExternalSecondFactorHarness.QueryOf(redirect).Keys.Should().BeEquivalentTo("code", "state");
    }

    [Fact]
    public async Task ASecondFactorIsRequired_ClearsTheExternalLoginCookie()
    {
        await _harness.StartAsync();

        _harness.VerifyTheExternalCookieWasCleared();
    }

    // Controls: each of these is a refusal like any other, today and after.
    public static TheoryData<string, string[]> OtherRefusals => new()
    {
        { "a wrong code", [TwoFactorErrors.TwoFactorInvalidCode] },
        { "the sign-in link's own refusal", [SignInLinkErrors.SecondFactorRequiredCode] },
        { "an account problem", ["Auth.AccountLocked"] },
        { "a second factor and another problem", [TwoFactorErrors.TwoFactorRequiredCode, "Auth.AccountLocked"] },
        { "another problem and a second factor", ["Auth.AccountLocked", TwoFactorErrors.TwoFactorRequiredCode] },
    };

    [Theory]
    [MemberData(nameof(OtherRefusals))]
    public async Task AnyOtherRefusal_RedirectsWithItsError_AndKeepsNothing(string refusal, string[] codes)
    {
        _harness.Answer = _ => Task.FromResult(Result.Failure<AuthenticationResponse>(
            [.. codes.Select(c => Error.Unauthorized(c, "Refused."))]));

        var redirect = await _harness.CompleteAsync();

        redirect.Should().Be($"{ExternalSecondFactorHarness.UIBaseUrl}/login?error={codes[0]}", refusal);
        _harness.Store.LiveEntries.Should().Be(0);
    }
}
