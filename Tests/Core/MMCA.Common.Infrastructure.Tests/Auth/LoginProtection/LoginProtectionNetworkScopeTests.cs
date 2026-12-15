using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Caching;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Auth.LoginProtection;

/// <summary>
/// STRIDE-D-002: the sign-in lockout counts per account AND client network (IPv4 /24, IPv6 /64), so
/// failures from one network never lock the account's owner out on another, while the per-account
/// ceiling still stops guessing spread across many networks. Runs over the real two-level cache and
/// counter store that <c>AddCaching</c> and <c>AddCommonHybridCache</c> register.
/// <para>
/// Everything runs on one frozen clock, the stores included: the first lockout lasts one second, so on
/// the system clock it could expire before a loaded machine reaches the check.
/// </para>
/// </summary>
public sealed class LoginProtectionNetworkScopeTests
{
    private const string TestEmail = "user@example.com";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task ALockoutFromOneNetwork_NeverRefusesTheAccountOnAnotherNetwork()
    {
        await using var provider = BuildProvider();
        var sut = CreateSut(provider, maxFailedAttempts: 5);
        var cancellationToken = TestContext.Current.CancellationToken;

        await FailAsync(sut, "198.51.100.7", times: 5, cancellationToken);

        (await sut.CheckLockoutAsync(TestEmail, "198.51.100.7", cancellationToken)).IsFailure.Should().BeTrue("the guessing network is locked");
        (await sut.CheckLockoutAsync(TestEmail, "203.0.113.7", cancellationToken)).IsSuccess.Should().BeTrue(
            "the account's owner on another network is not locked out by someone else's guesses");
        (await sut.CheckLockoutAsync(TestEmail, null, cancellationToken)).IsSuccess.Should().BeTrue(
            "a known network's lockout never stands in for the unknown-network bucket");
    }

    [Theory]
    [InlineData("198.51.100.7", "198.51.100.200", "198.51.101.7")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2:ffff:ffff:ffff:9", "2001:db8:1:3::1")]
    [InlineData("::ffff:198.51.100.7", "198.51.100.8", "198.51.99.7")]
    public async Task AddressesInOneNetwork_ShareTheLockout_AndTheNextNetworkDoesNot(string failingAddress, string sameNetwork, string nextNetwork)
    {
        await using var provider = BuildProvider();
        var sut = CreateSut(provider, maxFailedAttempts: 5);
        var cancellationToken = TestContext.Current.CancellationToken;

        await FailAsync(sut, failingAddress, times: 5, cancellationToken);

        (await sut.CheckLockoutAsync(TestEmail, sameNetwork, cancellationToken)).IsFailure.Should().BeTrue(
            "an IPv4 /24 or IPv6 /64 is one network, so rotating addresses inside it buys no fresh allowance");
        (await sut.CheckLockoutAsync(TestEmail, nextNetwork, cancellationToken)).IsSuccess.Should().BeTrue(
            "the neighboring network is a different network");
    }

    [Fact]
    public async Task UnknownAddresses_ShareOneBucket_ThatNeverLocksAKnownNetwork()
    {
        await using var provider = BuildProvider();
        var sut = CreateSut(provider, maxFailedAttempts: 5);
        var cancellationToken = TestContext.Current.CancellationToken;

        foreach (var unknown in new[] { null, string.Empty, "   ", "not-an-address", null })
        {
            await sut.IncrementFailedAttemptsAsync(TestEmail, unknown, cancellationToken);
        }

        (await sut.CheckLockoutAsync(TestEmail, null, cancellationToken)).IsFailure.Should().BeTrue(
            "missing and unparseable addresses count in one shared bucket per account");
        (await sut.CheckLockoutAsync(TestEmail, "garbage", cancellationToken)).IsFailure.Should().BeTrue();
        (await sut.CheckLockoutAsync(TestEmail, "198.51.100.7", cancellationToken)).IsSuccess.Should().BeTrue(
            "the unknown bucket falls back to nothing wider than itself, never to the whole account");
    }

    [Fact]
    public async Task ThePerAccountCeiling_LocksTheAccountOnEveryNetwork_WhenGuessesAreSpreadAcrossNetworks()
    {
        await using var provider = BuildProvider();
        var sut = CreateSut(provider, maxFailedAttempts: 5, maxFailedAttemptsPerAccount: 12);
        var cancellationToken = TestContext.Current.CancellationToken;

        // Eleven failures over four networks (3, 3, 3, 2): no network reaches its own limit of five.
        for (var network = 1; network <= 4; network++)
        {
            var address = string.Create(CultureInfo.InvariantCulture, $"198.51.{network}.7");
            await FailAsync(sut, address, times: network == 4 ? 2 : 3, cancellationToken);
            (await sut.CheckLockoutAsync(TestEmail, address, cancellationToken)).IsSuccess.Should().BeTrue("no single network reached its limit");
        }

        (await sut.CheckLockoutAsync(TestEmail, "203.0.113.7", cancellationToken)).IsSuccess.Should().BeTrue("11 failures are under the ceiling of 12");

        await sut.IncrementFailedAttemptsAsync(TestEmail, "198.51.4.7", cancellationToken);

        Result refused = await sut.CheckLockoutAsync(TestEmail, "203.0.113.7", cancellationToken);
        refused.IsFailure.Should().BeTrue("the 12th failure across networks reaches the per-account ceiling, which locks every network");
        var error = refused.Errors.Should().ContainSingle(e => e.Code == "Auth.TooManyAttempts").Subject;
        error.RetryAfter.Should().Be(
            TimeSpan.FromSeconds(1), "the account lockout stores when it ends, as the network lockout does, and the first one lasts one second");
    }

    [Fact]
    public async Task AResetWithTheAddress_ClearsThatNetworkAndTheAccountCount()
    {
        await using var provider = BuildProvider();
        var sut = CreateSut(provider, maxFailedAttempts: 5, maxFailedAttemptsPerAccount: 8);
        var cancellationToken = TestContext.Current.CancellationToken;
        await FailAsync(sut, "198.51.100.7", times: 5, cancellationToken);

        await sut.ResetFailedAttemptsAsync(TestEmail, "198.51.100.7", cancellationToken);

        (await sut.CheckLockoutAsync(TestEmail, "198.51.100.7", cancellationToken)).IsSuccess.Should().BeTrue("a sign-in proved the account on this network");
        await FailAsync(sut, "203.0.113.7", times: 4, cancellationToken);
        (await sut.CheckLockoutAsync(TestEmail, "192.0.2.7", cancellationToken)).IsSuccess.Should().BeTrue(
            "the reset cleared the per-account count too, so four more failures stay under the ceiling of eight");
    }

    [Fact]
    public async Task AnAccountLockout_StillRefusesThroughACacheOutage()
    {
        // A cache that answers every read with a miss and drops every write: the shipped cache's shape
        // during an outage. The counter-store marker keeps the account lockout.
        var softOutage = new Mock<ICacheService>();
        var settings = new LoginProtectionSettings { MaxFailedAttempts = 50, MaxFailedAttemptsPerAccount = 3 };
        var sut = new LoginProtectionService(softOutage.Object, new InMemoryCounterStore(_time), Options.Create(settings), timeProvider: _time);
        var cancellationToken = TestContext.Current.CancellationToken;

        foreach (var address in new[] { "198.51.1.7", "198.51.2.7", "198.51.3.7" })
        {
            await sut.IncrementFailedAttemptsAsync(TestEmail, address, cancellationToken);
        }

        (await sut.CheckLockoutAsync(TestEmail, "203.0.113.7", cancellationToken)).IsFailure.Should().BeTrue(
            "the account lockout is also a counter-store marker, which survives the cache outage");
    }

    [Fact]
    public async Task TheObsoleteEmailOnlyOverloads_CountInTheUnknownNetworkBucket()
    {
        await using var provider = BuildProvider();
        var sut = CreateSut(provider, maxFailedAttempts: 5);
        var cancellationToken = TestContext.Current.CancellationToken;

#pragma warning disable CS0618 // The compatibility path under test.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await sut.IncrementFailedAttemptsAsync(TestEmail, cancellationToken);
        }

        (await sut.CheckLockoutAsync(TestEmail, cancellationToken)).IsFailure.Should().BeTrue("the old overloads keep counting and locking");
#pragma warning restore CS0618
        (await sut.CheckLockoutAsync(TestEmail, null, cancellationToken)).IsFailure.Should().BeTrue("they forward a null address");
        (await sut.CheckLockoutAsync(TestEmail, "198.51.100.7", cancellationToken)).IsSuccess.Should().BeTrue(
            "an email-only caller can no longer lock the account out of a known network");
    }

    private static async Task FailAsync(LoginProtectionService sut, string address, int times, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < times; attempt++)
        {
            await sut.IncrementFailedAttemptsAsync(TestEmail, address, cancellationToken);
        }
    }

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton<IDistributedCache>(new LoginProtectionServiceHybridCacheTests.SharedStore());
        services.AddCaching();
        services.AddCommonHybridCache();
        return services.BuildServiceProvider();
    }

    private static LoginProtectionService CreateSut(
        ServiceProvider provider,
        int maxFailedAttempts,
        int maxFailedAttemptsPerAccount = 50) =>
        new(
            provider.GetRequiredService<ICacheService>(),
            provider.GetRequiredService<ICounterStore>(),
            Options.Create(new LoginProtectionSettings
            {
                MaxFailedAttempts = maxFailedAttempts,
                MaxFailedAttemptsPerAccount = maxFailedAttemptsPerAccount,
            }),
            timeProvider: provider.GetRequiredService<TimeProvider>());
}
