using System.Net;
using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.RateLimiting;
using MMCA.Common.API.Startup;
using Moq;
using StackExchange.Redis;

namespace MMCA.Common.API.Tests.RateLimiting;

/// <summary>
/// STRIDE-D-001: the global limiter meters anonymous traffic per client address
/// (<see cref="RateLimitingSettings.AnonymousPermitLimit"/>), re-keys a proven trusted UI host's calls
/// to the visitor it forwards, and never reads <c>X-Forwarded-For</c> for any other sender.
/// </summary>
public sealed class AnonymousRateLimitPartitionTests
{
    private const string Secret = "trusted-caller-secret-for-tests-0123456789";
    private const string UiHostAddress = "10.0.0.4";
    private const string Visitor = "198.51.100.23";

    // ── Partition selection ──
    [Fact]
    public void AnAnonymousRequest_ByDefault_CountsInAWindowPerClientAddress() =>
        Partition(Ctx(ip: "203.0.113.9"), new RateLimitingSettings())
            .PartitionKey.Should().Be("anon:203.0.113.9");

    [Theory]
    [InlineData(0)]
    [InlineData(null)]
    public void AnAnonymousRequest_WithTheLimitOff_TakesNoLimiter(int? permitLimit) =>
        Partition(Ctx(ip: "203.0.113.9"), new RateLimitingSettings { AnonymousPermitLimit = permitLimit })
            .PartitionKey.Should().Be("__anonymous", "a service behind MmcaGateway turns the window off");

    [Fact]
    public void AnAnonymousRequest_WithNoAddress_TakesNoLimiter() =>
        Partition(Ctx(), new RateLimitingSettings())
            .PartitionKey.Should().Be("__unknown-ip", "an in-process host must not collapse into one shared bucket");

    [Fact]
    public void AddressesInOneSlash64_ShareOneWindow()
    {
        var settings = new RateLimitingSettings();

        Partition(Ctx(ip: "2001:db8:1:2::1"), settings).PartitionKey.Should().Be("anon:2001:db8:1:2::/64");
        Partition(Ctx(ip: "2001:db8:1:2:ffff::9"), settings).PartitionKey.Should().Be("anon:2001:db8:1:2::/64", "rotating inside one /64 is one client");
    }

    [Fact]
    public void AnAnonymousHubRequest_KeepsItsOwnWindow_EvenWithTheAnonymousLimitOff() =>
        Partition(Ctx(path: "/hubs/notifications/negotiate", ip: "203.0.113.9"), new RateLimitingSettings { AnonymousPermitLimit = 0 })
            .PartitionKey.Should().Be("203.0.113.9");

    [Fact]
    public void AnAnonymousWindow_NeverSharesALimiterWithAnAuthenticatedCallerKeyedOnTheSameAddress()
    {
        var settings = new RateLimitingSettings();
        var anonymous = Partition(Ctx(ip: "203.0.113.9"), settings).PartitionKey;
        var authenticated = Partition(Ctx(ip: "203.0.113.9", authenticated: true), settings).PartitionKey;

        authenticated.Should().Be("203.0.113.9", "an account with no subject or name falls back to its address");
        anonymous.Should().NotBe(authenticated);
    }

    // ── Trusted internal callers ──
    [Theory]
    [InlineData(Visitor, Visitor)]
    [InlineData("192.0.2.1, " + Visitor, Visitor)]
    [InlineData("[2001:db8::5]:443", "2001:db8::/64")]
    public void AProvenTrustedCaller_CountsPerTheVisitorItForwards(string forwardedFor, string expectedKey) =>
        Partition(Ctx(ip: UiHostAddress, callerKey: Secret, forwardedFor: forwardedFor), Trusting())
            .PartitionKey.Should().Be("anon:" + expectedKey, "a UI host's visitors must not share its own address's window");

    [Fact]
    public void AProvenTrustedCaller_ForwardingNoVisitor_CountsAgainstItsOwnAddress() =>
        Partition(Ctx(ip: UiHostAddress, callerKey: Secret), Trusting())
            .PartitionKey.Should().Be("anon:" + UiHostAddress);

    [Fact]
    public void AWrongSecret_LeavesForwardedForUnread() =>
        Partition(Ctx(ip: UiHostAddress, callerKey: "guess", forwardedFor: Visitor), Trusting())
            .PartitionKey.Should().Be("anon:" + UiHostAddress, "a forged X-Forwarded-For from an arbitrary sender buys nothing (STRIDE-S-006)");

    [Fact]
    public void NoConfiguredSecret_TrustsNoCaller() =>
        Partition(Ctx(ip: UiHostAddress, callerKey: Secret, forwardedFor: Visitor), new RateLimitingSettings())
            .PartitionKey.Should().Be("anon:" + UiHostAddress);

    [Fact]
    public void ASecretSentTwice_IsNotProof()
    {
        var context = Ctx(ip: UiHostAddress, forwardedFor: Visitor);
        context.Request.Headers["X-Internal-Caller-Key"] = new[] { "guess", Secret };

        Partition(context, Trusting()).PartitionKey.Should().Be("anon:" + UiHostAddress, "a caller must not spray candidates in one request");
    }

    // ── Shared counter ──
    [Fact]
    public async Task TheAnonymousWindow_OnTheSharedCounter_UsesItsOwnScope_AndFailsOpenOnARedisFault()
    {
        var keys = new List<string>();
        var database = new Mock<IDatabase>();
        database.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .Callback<string, RedisKey[]?, RedisValue[]?, CommandFlags>((_, scriptKeys, _, _) => keys.Add(scriptKeys![0].ToString()))
            .ReturnsAsync(RedisResult.Create((RedisValue)1L));
        var connection = new Mock<IConnectionMultiplexer>();
        connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(database.Object);
        await using var provider = new ServiceCollection()
            .AddSingleton(connection.Object)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Application:Namespace"] = "adc" })
                .Build())
            .BuildServiceProvider();
        var context = Ctx(ip: "203.0.113.9");
        context.RequestServices = provider;

        var partition = Partition(context, new RateLimitingSettings { Distributed = true });
        await using var limiter = partition.Factory(partition.PartitionKey);
        using var lease = await limiter.AcquireAsync(1, TestContext.Current.CancellationToken);

        keys.Should().ContainSingle().Which.Should().StartWith("rl:adc:anonymous:anon:203.0.113.9:");
        limiter.Should().BeOfType<RedisFixedWindowRateLimiter>();
        ((bool)typeof(RedisFixedWindowRateLimiter)
                .GetField("_countLocallyOnFault", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(limiter)!)
            .Should().BeFalse("the anonymous window protects capacity, so a Redis outage must not refuse healthy traffic");
    }

    private static System.Threading.RateLimiting.RateLimitPartition<string> Partition(HttpContext context, RateLimitingSettings settings) =>
        WebApplicationBuilderExtensions.GlobalRateLimitPartition(context, settings);

    private static RateLimitingSettings Trusting() => new() { TrustedCallerSecret = Secret };

    private static DefaultHttpContext Ctx(
        string path = "/api/events",
        string? ip = null,
        string? callerKey = null,
        string? forwardedFor = null,
        bool authenticated = false)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (ip is not null)
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        }

        if (callerKey is not null)
        {
            context.Request.Headers["X-Internal-Caller-Key"] = callerKey;
        }

        if (forwardedFor is not null)
        {
            context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        }

        if (authenticated)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([], authenticationType: "TestAuth"));
        }

        return context;
    }
}
