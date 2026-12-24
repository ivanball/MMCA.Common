using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;

namespace MMCA.Common.UI.Services.Connectivity;

/// <summary>
/// The server-certificate rule for the DEBUG build of a native head: a certificate that validates is
/// always accepted, and a failing one only when the request goes to a development address. A Debug build
/// can so reach a gateway on the ASP.NET dev certificate (issued for localhost) over the LAN or from the
/// emulator, while a call to any public host (the embedded settings may name a production gateway) keeps
/// full TLS validation.
/// </summary>
/// <remarks>
/// A development address is <c>localhost</c>, a loopback address, an RFC 1918 private IPv4 range
/// (10/8, which includes the Android emulator's host alias 10.0.2.2, 172.16/12, 192.168/16), IPv4
/// link-local (169.254/16), or an IPv6 link-local or unique-local address. A host NAME other than
/// localhost never qualifies, so DNS cannot steer a public name onto the relaxed rule.
/// <para>
/// Install it inside <c>#if DEBUG</c>:
/// <c>services.AddHttpClient("APIClient").ConfigurePrimaryHttpMessageHandler(DevelopmentCertificatePolicy.CreateHandler)</c>.
/// </para>
/// </remarks>
[UnsupportedOSPlatform("browser")]
public static class DevelopmentCertificatePolicy
{
    /// <summary>
    /// The validation callback: accepts a clean certificate, and a failing one only for a
    /// development address.
    /// </summary>
    /// <param name="sender">What the TLS layer passes: the request message, or the SSL stream.</param>
    /// <param name="sslPolicyErrors">The validation outcome.</param>
    /// <returns><see langword="true"/> when the connection may proceed.</returns>
    public static bool Accept(object? sender, SslPolicyErrors sslPolicyErrors) =>
        sslPolicyErrors == SslPolicyErrors.None || IsDevelopmentHost(HostOf(sender));

    /// <summary>
    /// Creates a primary handler that validates through <see cref="Accept"/>. It is the managed
    /// <see cref="SocketsHttpHandler"/> rather than the platform's own, because Android's native TLS layer
    /// refuses the dev certificate before a .NET callback runs.
    /// </summary>
    /// <returns>A new handler; the client factory owns it.</returns>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (sender, _, _, errors) => Accept(sender, errors),
        },
    };

    /// <summary>The host the connection is for, read off whichever object the TLS layer passed.</summary>
    /// <param name="sender">The callback's sender.</param>
    /// <returns>The host, or <see langword="null"/> when it cannot be determined (which refuses).</returns>
    internal static string? HostOf(object? sender) => sender switch
    {
        HttpRequestMessage { RequestUri: { } uri } => uri.Host,
        SslStream stream => stream.TargetHostName,
        _ => null,
    };

    /// <summary>Whether <paramref name="host"/> is a development address (see the remarks).</summary>
    /// <param name="host">A host name or an IP literal (an IPv6 literal may keep its brackets).</param>
    /// <returns><see langword="true"/> for localhost, loopback, private and link-local addresses.</returns>
    internal static bool IsDevelopmentHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host.Trim('[', ']'), out var address))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return IPAddress.IsLoopback(address)
            || (address.AddressFamily == AddressFamily.InterNetworkV6
                ? address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal
                : IsPrivateOrLinkLocalIPv4(address.GetAddressBytes()));
    }

    // RFC 1918 (10/8, 172.16/12, 192.168/16) and IPv4 link-local (169.254/16).
    private static bool IsPrivateOrLinkLocalIPv4(byte[] bytes) =>
        bytes[0] == 10
        || bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31
        || bytes[0] == 192 && bytes[1] == 168
        || bytes[0] == 169 && bytes[1] == 254;
}
