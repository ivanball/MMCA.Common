using System.Globalization;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.Localization;

namespace MMCA.Common.API.Tests.Localization;

/// <summary>
/// The refusals of a second-factor removal in the edge error texts: both new codes have an English and a
/// Spanish text, and the refusal of one's own account speaks of this action too.
/// </summary>
public sealed class TwoFactorRemovalLocalizationTests
{
    private const string Fallback = "no text for this code";

    [Theory]
    [InlineData("UserAdministration.IdentityCheckInvalid")]
    [InlineData("UserAdministration.RemovalNotRecorded")]
    public void ANewCode_HasItsOwnTextInBothLanguages(string code)
    {
        var english = Localize("en-US", code);
        var spanish = Localize("es", code);

        english.Should().NotBeNullOrWhiteSpace().And.NotBe(Fallback);
        spanish.Should().NotBeNullOrWhiteSpace().And.NotBe(Fallback).And.NotBe(english);
    }

    // "factor" is the word both languages share for it: two-factor, second factor, dos factores, segundo factor.
    [Theory]
    [InlineData("en-US")]
    [InlineData("es")]
    public void TheOwnAccountRefusal_NamesTheSecondFactorToo(string culture) =>
        Localize(culture, "UserAdministration.Self").Should().ContainEquivalentOf("factor");

    private static string Localize(string culture, string code)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddErrorLocalization();
        using var provider = services.BuildServiceProvider();

        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(culture);
            return provider.GetRequiredService<IErrorLocalizer>().Localize(code, Fallback);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }
}
