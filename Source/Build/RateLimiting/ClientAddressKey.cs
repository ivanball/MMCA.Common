using System.Net;
using System.Net.Sockets;

namespace MMCA.Common.RateLimiting;

/// <summary>
/// The one client-address key every per-IP rate-limit partition uses: the API's auth-ip throttle, its
/// anonymous-hub partition, global fallback and MCP fallback, the registration cap, the Blazor host's
/// edge limiter, and the gateway's per-IP window, per-visitor window and named route policies.
/// </summary>
/// <remarks>
/// <para>
/// Keying on the raw <see cref="IPAddress.ToString"/> has two holes. An IPv6 subscriber normally holds a
/// whole /64 (2^64 addresses), so rotating the low 64 bits buys a fresh window per request and defeats
/// every per-IP bound, the credential-submission throttles included. And an IPv4-mapped address
/// (<c>::ffff:a.b.c.d</c>) and the plain IPv4 address are two spellings of one client, so a dual-stack
/// hop could give one visitor two windows. This key unmaps an IPv4-mapped address to IPv4 and masks an
/// IPv6 address to its /64 prefix, so both collapse to one partition.
/// </para>
/// <para>
/// Not for the idempotency filter's anonymous subject: that key keeps users' cached replays apart, it is
/// not a limiter, and masking it to /64 would let neighbours share each other's replays.
/// </para>
/// <para>
/// One source file, compiled as an internal type into each package that partitions by client address
/// (<c>MMCA.Common.API</c>, <c>MMCA.Common.Infrastructure</c>, <c>MMCA.Common.Aspire</c>,
/// <c>MMCA.Common.UI.Web</c> and <c>MMCA.Common.Gateway</c>) through a <c>Compile Include ... Link</c>,
/// because the Gateway package references no MMCA project.
/// </para>
/// </remarks>
internal static class ClientAddressKey
{
    /// <summary>The IPv6 prefix length one client is assumed to hold.</summary>
    internal const int IPv6PrefixLength = 64;

    /// <summary>Returns the partition key for a client address.</summary>
    /// <param name="address">The connection's remote address, if any.</param>
    /// <returns>
    /// The IPv4 address as text, an IPv6 address as its /64 prefix in CIDR form, or
    /// <see langword="null"/> when there is no address.
    /// </returns>
    internal static string? For(IPAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4().ToString();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        bytes[(IPv6PrefixLength / 8)..].Clear();

        // A new address drops the scope id, so a link-local zone index cannot split a client either.
        return string.Concat(new IPAddress(bytes).ToString(), "/64");
    }

    /// <summary>
    /// Returns the partition key for a client address held as text (a value already read from the
    /// connection), or the trimmed text itself when it does not parse as an address.
    /// </summary>
    /// <param name="address">The address text.</param>
    /// <returns>The partition key.</returns>
    internal static string For(string address)
    {
        var trimmed = address.Trim();
        return IPAddress.TryParse(trimmed, out var parsed) ? For(parsed)! : trimmed;
    }
}
