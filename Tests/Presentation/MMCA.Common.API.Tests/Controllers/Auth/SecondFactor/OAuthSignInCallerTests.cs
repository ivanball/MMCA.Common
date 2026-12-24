using System.Net;
using AwesomeAssertions;
using MMCA.Common.API.Controllers;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.API.Tests.Controllers.Auth.SecondFactor;

/// <summary>
/// Who is signing in, as <see cref="OAuthControllerBase"/> tells the account: the caller's address and
/// user agent, read as password sign-in reads them, are those of the call being answered. The redeem lock
/// covers that sign-in, so it must outlive a slow one.
/// </summary>
public sealed class OAuthSignInCallerTests : IDisposable
{
    private static readonly IPAddress CompletionAddress = IPAddress.Parse("203.0.113.7");
    private static readonly IPAddress ExchangeAddress = IPAddress.Parse("198.51.100.24");

    private readonly ExternalSecondFactorHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Fact]
    public async Task TheCompletion_PassesTheCallersAddressAndUserAgent()
    {
        _harness.Answer = _ => Task.FromResult(Result.Success(_harness.TokenPair));
        _harness.ClientAddress = CompletionAddress;
        _harness.ClientUserAgent = "completion-agent";

        await _harness.CompleteAsync();

        var call = _harness.Calls.Should().ContainSingle().Subject;
        call.IpAddress.Should().Be("203.0.113.7");
        call.UserAgent.Should().Be("completion-agent");
    }

    [Theory]
    [InlineData(ExternalSecondFactorHarness.RightCode)]
    [InlineData(ExternalSecondFactorHarness.WrongCode)]
    public async Task TheExchange_PassesItsOwnCallersAddressAndUserAgent_NotTheCompletions(string twoFactorCode)
    {
        _harness.ClientAddress = CompletionAddress;
        _harness.ClientUserAgent = "completion-agent";
        var code = await _harness.StartAsync();
        _harness.ClientAddress = ExchangeAddress;
        _harness.ClientUserAgent = "exchange-agent";

        await _harness.ExchangeAsync(code, twoFactorCode);

        var call = _harness.CallsWithACode.Should().ContainSingle().Subject;
        call.IpAddress.Should().Be("198.51.100.24", "a wrong code counts against the network it came from");
        call.UserAgent.Should().Be("exchange-agent");
    }

    [Fact]
    public async Task TheRedeemLock_IsHeldForThirtySeconds_AndWaitedForFive()
    {
        await _harness.ExchangeAsync("ANY-CODE");

        var request = _harness.Lock.Requests.Should().ContainSingle().Subject;
        request.TimeToLive.Should().Be(TimeSpan.FromSeconds(30));
        request.Wait.Should().Be(TimeSpan.FromSeconds(5));
    }
}
