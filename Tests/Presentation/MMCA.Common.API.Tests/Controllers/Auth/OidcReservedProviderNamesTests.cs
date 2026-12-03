using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Routing;
using MMCA.Common.API.Controllers;
using MMCA.Common.Shared.Auth.ExternalProviders;

namespace MMCA.Common.API.Tests.Controllers.Auth;

/// <summary>
/// UI-207: the reserved OIDC provider names are exactly the literal route segments of
/// <see cref="OAuthControllerBase"/>. A new literal route under <c>auth/oauth/</c> that is not reserved
/// would be shadowed by (or shadow) an OIDC section of the same name, so adding one fails this test
/// until the shared list names it, and the API and the UI pick it up together.
/// </summary>
public sealed class OidcReservedProviderNamesTests
{
    [Fact]
    public void TheReservedNames_AreTheControllersLiteralRouteSegments()
    {
        var literalSegments = typeof(OAuthControllerBase)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .SelectMany(method => method.GetCustomAttributes<HttpMethodAttribute>())
            .Select(attribute => attribute.Template)
            .Where(template => !string.IsNullOrEmpty(template) && !template.Contains('{', StringComparison.Ordinal))
            .Select(template => template!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        literalSegments.Should().NotBeEmpty();
        OidcReservedProviderNames.All.Should().BeEquivalentTo(literalSegments);
    }

    [Theory]
    [InlineData("Google")]
    [InlineData("COMPLETE")]
    [InlineData("discover")]
    public void IsReserved_IgnoresCase(string name) =>
        OidcReservedProviderNames.IsReserved(name).Should().BeTrue();

    [Fact]
    public void IsReserved_AnOrdinaryProviderName_IsNotReserved() =>
        OidcReservedProviderNames.IsReserved("contoso").Should().BeFalse();
}
