using AwesomeAssertions;
using MMCA.Common.UI.Services.Capabilities.Interop;

namespace MMCA.Common.UI.Tests.Services.Capabilities.Interop;

/// <summary>
/// G26-5: the external-link scheme allow-list that <c>ExternalLink</c> renders through and the MAUI
/// link service launches through. Contact and authenticator schemes pass; script, file, data and
/// app schemes (including obfuscated ones a browser would still honor) are refused.
/// </summary>
public sealed class ExternalLinkSchemeTests
{
    [Theory]
    [InlineData("https://example.com/talk")]
    [InlineData("http://example.com/")]
    [InlineData("HTTPS://EXAMPLE.COM/")]
    [InlineData("mailto:support@example.com")]
    [InlineData("tel:+14045550100")]
    [InlineData("sms:+14045550100")]
    [InlineData("otpauth://totp/MMCA:user@example.com?secret=ABC&issuer=MMCA")]
    public void AllowedSchemes_ArePermitted(string value)
    {
        ExternalLinkScheme.IsAllowed(new Uri(value)).Should().BeTrue();
        ExternalLinkScheme.IsSafeHref(value).Should().BeTrue();
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JavaScript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("file:///etc/passwd")]
    [InlineData("intent://scan/#Intent;scheme=zxing;end")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("someapp://open?id=1")]
    public void OtherSchemes_AreRefused(string value)
    {
        ExternalLinkScheme.IsAllowed(new Uri(value)).Should().BeFalse();
        ExternalLinkScheme.IsSafeHref(value).Should().BeFalse();
    }

    [Theory]
    [InlineData(" javascript:alert(1)")]
    [InlineData("java\tscript:alert(1)")]
    [InlineData("java\nscript:alert(1)")]
    [InlineData(@"C:\Windows\win.ini")]
    public void ObfuscatedOrUnparsableSchemes_AreRefusedAsHrefs(string value) =>
        ExternalLinkScheme.IsSafeHref(value).Should().BeFalse();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/privacy")]
    [InlineData("privacy")]
    [InlineData("//example.com/terms")]
    [InlineData("/search?q=a:b")]
    [InlineData("#section:2")]
    public void RelativeReferences_AreSafeHrefs(string? value) =>
        ExternalLinkScheme.IsSafeHref(value).Should().BeTrue();

    [Fact]
    public void ARelativeUri_IsNotAllowedToLaunch() =>
        ExternalLinkScheme.IsAllowed(new Uri("/privacy", UriKind.Relative)).Should().BeFalse();
}
