using AwesomeAssertions;
using MMCA.Common.Shared.Http;

namespace MMCA.Common.Shared.Tests.Http;

/// <summary>
/// The absolute-https predicate: only an absolute URI on the https scheme passes, in both the text
/// and the <see cref="Uri"/> form; null and empty fail (an optional field says so at the call site).
/// </summary>
public sealed class HttpsUrlTests
{
    [Theory]
    [InlineData("https://example.com")]
    [InlineData("https://example.com/images/a.png?size=2")]
    [InlineData("HTTPS://EXAMPLE.COM/a")]
    public void IsAbsoluteHttps_AbsoluteHttpsText_IsTrue(string value) =>
        HttpsUrl.IsAbsoluteHttps(value).Should().BeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://example.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("ftp://example.com/file")]
    [InlineData("/images/a.png")]
    [InlineData("images/a.png")]
    [InlineData("//example.com/a.png")]
    public void IsAbsoluteHttps_AnythingElse_IsFalse(string? value) =>
        HttpsUrl.IsAbsoluteHttps(value).Should().BeFalse();

    [Fact]
    public void IsAbsoluteHttps_AbsoluteHttpsUri_IsTrue() =>
        HttpsUrl.IsAbsoluteHttps(new Uri("https://example.com/track?id=1")).Should().BeTrue();

    [Fact]
    public void IsAbsoluteHttps_HttpUri_IsFalse() =>
        HttpsUrl.IsAbsoluteHttps(new Uri("http://example.com/track")).Should().BeFalse();

    [Fact]
    public void IsAbsoluteHttps_RelativeUri_IsFalse() =>
        HttpsUrl.IsAbsoluteHttps(new Uri("track/1", UriKind.Relative)).Should().BeFalse();

    [Fact]
    public void IsAbsoluteHttps_NullUri_IsFalse() =>
        HttpsUrl.IsAbsoluteHttps((Uri?)null).Should().BeFalse();
}
