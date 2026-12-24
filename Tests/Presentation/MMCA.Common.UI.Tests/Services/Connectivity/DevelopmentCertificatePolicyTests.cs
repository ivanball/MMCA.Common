using System.Net.Security;
using AwesomeAssertions;
using MMCA.Common.UI.Services.Connectivity;

namespace MMCA.Common.UI.Tests.Services.Connectivity;

/// <summary>
/// The Debug build's certificate rule for a native head (<see cref="DevelopmentCertificatePolicy"/>). The
/// embedded settings may name a production gateway, so a failing certificate is accepted only for a
/// development address (loopback, RFC 1918, link-local, the emulator's 10.0.2.2); every public host
/// keeps full TLS validation.
/// </summary>
public sealed class DevelopmentCertificatePolicyTests
{
    [Theory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("10.0.2.2")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("192.168.1.20")]
    [InlineData("169.254.10.10")]
    [InlineData("[fe80::1]")]
    [InlineData("[fd00::5]")]
    public void ADevelopmentAddress_MayUseAnUntrustedCertificate(string host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"https://{host}:6001/events"));

        DevelopmentCertificatePolicy.Accept(request, SslPolicyErrors.RemoteCertificateNameMismatch).Should().BeTrue();
    }

    [Theory]
    [InlineData("gateway.example-1a2b3c4d.eastus2.azurecontainerapps.io")]
    [InlineData("example.com")]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("172.15.255.255")]
    [InlineData("192.169.1.1")]
    [InlineData("11.0.0.1")]
    [InlineData("localhost.example.com")]
    [InlineData("[2001:4860:4860::8888]")]
    public void APublicHost_KeepsFullTlsValidation(string host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"https://{host}/events"));

        DevelopmentCertificatePolicy.Accept(request, SslPolicyErrors.RemoteCertificateChainErrors).Should().BeFalse();
    }

    [Fact]
    public void AValidCertificate_IsAcceptedForAnyHost()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://example.com/"));

        DevelopmentCertificatePolicy.Accept(request, SslPolicyErrors.None).Should().BeTrue();
    }

    [Fact]
    public void AnUnknownSender_IsRefusedWhenTheCertificateFails()
    {
        DevelopmentCertificatePolicy.Accept(new object(), SslPolicyErrors.RemoteCertificateNotAvailable).Should().BeFalse();
        DevelopmentCertificatePolicy.Accept(null, SslPolicyErrors.RemoteCertificateChainErrors).Should().BeFalse();
    }

    /// <summary>The handler a head installs asks the rule, on the managed TLS stack.</summary>
    [Fact]
    public void TheHandler_ValidatesThroughTheRule()
    {
        using var handler = DevelopmentCertificatePolicy.CreateHandler();
        using var local = new HttpRequestMessage(HttpMethod.Get, new Uri("https://10.0.2.2:6001/"));
        using var remote = new HttpRequestMessage(HttpMethod.Get, new Uri("https://example.com/"));

        var validate = handler.SslOptions.RemoteCertificateValidationCallback;

        validate.Should().NotBeNull();
        validate(local, null, null, SslPolicyErrors.RemoteCertificateNameMismatch).Should().BeTrue();
        validate(remote, null, null, SslPolicyErrors.RemoteCertificateNameMismatch).Should().BeFalse();
    }
}
