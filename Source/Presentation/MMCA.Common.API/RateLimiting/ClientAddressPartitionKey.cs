using System.Net;
using MMCA.Common.RateLimiting;

namespace MMCA.Common.API.RateLimiting;

/// <summary>
/// The client-address partition key every framework per-IP rate limiter uses, published for an
/// app's own limiter so it partitions the same way instead of hand-copying the rule: an IPv4-mapped
/// IPv6 address (<c>::ffff:a.b.c.d</c>) is unmapped to plain IPv4, and an IPv6 address is masked to
/// its /64 prefix (one subscriber normally holds the whole /64, so keying on the full address would
/// give each rotated address a fresh window).
/// </summary>
/// <remarks>
/// A partition key for a limiter, never an identity: neighbours on one /64 share a window by design.
/// Do not use it where two clients must stay apart (an idempotency subject, a cache key). An app that
/// excludes private or loopback ranges from a limiter keeps that filter of its own and calls this for
/// the addresses it does limit.
/// </remarks>
public static class ClientAddressPartitionKey
{
    /// <summary>Returns the partition key for a client address.</summary>
    /// <param name="address">The connection's remote address (<c>HttpContext.Connection.RemoteIpAddress</c>), if any.</param>
    /// <returns>
    /// The IPv4 address as text, an IPv6 address as its /64 prefix in CIDR form (<c>2001:db8::/64</c>),
    /// or <see langword="null"/> when there is no address.
    /// </returns>
    public static string? For(IPAddress? address) => ClientAddressKey.For(address);

    /// <summary>
    /// Returns the partition key for a client address held as text (a value already read from the
    /// connection or a forwarded header), or the trimmed text itself when it does not parse as an
    /// address.
    /// </summary>
    /// <param name="address">The address text.</param>
    /// <returns>The partition key.</returns>
    public static string For(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return ClientAddressKey.For(address);
    }
}
