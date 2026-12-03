using System.Net;
using AwesomeAssertions;
using MMCA.Common.RateLimiting;

namespace MMCA.Common.Gateway.Tests.RateLimiting;

/// <summary>
/// M1 / ASP-105: the one per-IP partition key every MMCA limiter uses (API, Aspire edge, UI.Web,
/// Gateway route policies and the registration cap), compiled into each package from one linked
/// source. An IPv6 client is keyed by its /64, because one host routinely holds a whole /64 and
/// would otherwise rotate past any per-address limit; an IPv4-mapped IPv6 address is keyed as the
/// IPv4 address it carries, so a dual-stack listener cannot hand one client two buckets.
/// </summary>
public sealed class ClientAddressKeyTests
{
    [Fact]
    public void For_IPv4_IsTheAddressItself() =>
        ClientAddressKey.For(IPAddress.Parse("203.0.113.9")).Should().Be("203.0.113.9");

    [Fact]
    public void For_IPv4MappedIPv6_IsTheIPv4Address() =>
        ClientAddressKey.For(IPAddress.Parse("::ffff:203.0.113.9")).Should().Be("203.0.113.9");

    [Fact]
    public void For_TwoAddressesInOneSlash64_ShareAKey()
    {
        var first = ClientAddressKey.For(IPAddress.Parse("2001:db8:1:2:aaaa:bbbb:cccc:1"));
        var second = ClientAddressKey.For(IPAddress.Parse("2001:db8:1:2::ffff"));

        first.Should().Be(second).And.Be("2001:db8:1:2::/64");
    }

    [Fact]
    public void For_AddressesInDifferentSlash64s_DoNotShareAKey() =>
        ClientAddressKey.For(IPAddress.Parse("2001:db8:1:2::1"))
            .Should().NotBe(ClientAddressKey.For(IPAddress.Parse("2001:db8:1:3::1")));

    [Fact]
    public void For_NullAddress_IsNull() =>
        ClientAddressKey.For((IPAddress?)null).Should().BeNull();

    [Theory]
    [InlineData(" 2001:db8:1:2::9 ", "2001:db8:1:2::/64")]
    [InlineData("::ffff:198.51.100.4", "198.51.100.4")]
    [InlineData(" 198.51.100.4", "198.51.100.4")]
    [InlineData("not-an-address", "not-an-address")]
    public void For_Text_TrimsAndNormalizesAParsableAddress(string text, string expected) =>
        ClientAddressKey.For(text).Should().Be(expected);
}
