using System.Net;
using AwesomeAssertions;
using MMCA.Common.API.RateLimiting;

namespace MMCA.Common.API.Tests.RateLimiting;

/// <summary>
/// The public client-address partition key: IPv4 as is, IPv4-mapped IPv6 unmapped, IPv6 masked to
/// its /64, and the text form parsing an address or passing unparseable text through trimmed.
/// </summary>
public sealed class ClientAddressPartitionKeyTests
{
    [Fact]
    public void For_NullAddress_IsNull() =>
        ClientAddressPartitionKey.For((IPAddress?)null).Should().BeNull();

    [Fact]
    public void For_IPv4_IsTheAddressText() =>
        ClientAddressPartitionKey.For(IPAddress.Parse("203.0.113.7")).Should().Be("203.0.113.7");

    [Fact]
    public void For_IPv4MappedIPv6_IsUnmappedToIPv4() =>
        ClientAddressPartitionKey.For(IPAddress.Parse("::ffff:203.0.113.7")).Should().Be("203.0.113.7");

    [Fact]
    public void For_IPv6_IsMaskedToItsSlash64()
    {
        var first = ClientAddressPartitionKey.For(IPAddress.Parse("2001:db8:1:2:aaaa:bbbb:cccc:dddd"));
        var rotated = ClientAddressPartitionKey.For(IPAddress.Parse("2001:db8:1:2:1111:2222:3333:4444"));

        first.Should().Be("2001:db8:1:2::/64");
        rotated.Should().Be(first, "rotating the low 64 bits must not buy a fresh window");
    }

    [Fact]
    public void For_DifferentSlash64s_AreDifferentPartitions() =>
        ClientAddressPartitionKey.For(IPAddress.Parse("2001:db8:1:3::1"))
            .Should().NotBe(ClientAddressPartitionKey.For(IPAddress.Parse("2001:db8:1:2::1")));

    [Theory]
    [InlineData(" 203.0.113.7 ", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData(" not-an-address ", "not-an-address")]
    public void For_Text_ParsesOrPassesThroughTrimmed(string address, string expected) =>
        ClientAddressPartitionKey.For(address).Should().Be(expected);

    [Fact]
    public void For_NullText_Throws()
    {
        var act = () => ClientAddressPartitionKey.For((string)null!);

        act.Should().Throw<ArgumentNullException>();
    }
}
