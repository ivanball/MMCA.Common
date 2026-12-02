using System.Net;
using AwesomeAssertions;
using MMCA.Common.Testing.Conformance.UiHost;
using Xunit;

namespace MMCA.Common.Testing.Tests.Conformance.UiHost;

/// <summary>
/// The redirect check behind <see cref="FallbackAuthorizationTestsBase{TEntryPoint}"/>'s public-path
/// theory. The session-cookie scheme challenges with a 302 to <c>/login?returnUrl=...</c>, never a
/// 401, so a public page that turned gated has to fail on that redirect.
/// </summary>
public sealed class FallbackAuthorizationTestsBaseTests
{
    [Theory]
    [InlineData("/login?returnUrl=%2F")]
    [InlineData("/login")]
    [InlineData("/Login/?returnUrl=%2Fregister")]
    [InlineData("http://localhost/login?returnUrl=%2Fforgot-password")]
    public void ARedirectToTheSignInPage_IsAChallenge(string location)
    {
        using var response = Redirect(HttpStatusCode.Redirect, location);

        FallbackAuthorizationTestsBase<object>.IsSignInChallenge(response).Should().BeTrue();
    }

    [Fact]
    public void ATemporaryRedirectToTheSignInPage_IsAChallenge()
    {
        using var response = Redirect(HttpStatusCode.TemporaryRedirect, "/login?returnUrl=%2F");

        FallbackAuthorizationTestsBase<object>.IsSignInChallenge(response).Should().BeTrue();
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/login-help")]
    [InlineData("/account/login")]
    [InlineData("http://localhost/?culture=en-US")]
    public void ARedirectAnywhereElse_IsNotAChallenge(string location)
    {
        using var response = Redirect(HttpStatusCode.Redirect, location);

        FallbackAuthorizationTestsBase<object>.IsSignInChallenge(response)
            .Should().BeFalse("the culture endpoint, for one, legitimately redirects to its redirectUri");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    public void ANonRedirect_IsNotAChallenge_EvenWithALoginLocation(HttpStatusCode status)
    {
        using var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri("/login", UriKind.Relative);

        FallbackAuthorizationTestsBase<object>.IsSignInChallenge(response).Should().BeFalse();
    }

    [Fact]
    public void ARedirectWithoutALocation_IsNotAChallenge()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Redirect);

        FallbackAuthorizationTestsBase<object>.IsSignInChallenge(response).Should().BeFalse();
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status, string location) =>
        new(status) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };
}
