using System.Collections;
using System.Globalization;
using System.Resources;
using AwesomeAssertions;
using MMCA.Common.UI.Resources;

namespace MMCA.Common.UI.Tests.Globalization;

/// <summary>
/// Pins one name for the terms document in the shared strings, the one the legal page itself carries:
/// "Terms of Use", in Spanish "Términos de uso". The resource keys keep their own names.
/// </summary>
public sealed class TermsOfUseResourceTests
{
    private static readonly ResourceManager Shared = new(typeof(SharedResource));

    [Theory]
    [InlineData("en", "Legal.TermsOfService", "Terms of Use")]
    [InlineData("en", "Auth.Register.AcceptTerms.Required", "You must accept the Terms of Use to register.")]
    [InlineData("es", "Legal.TermsOfService", "Términos de uso")]
    [InlineData("es", "Auth.Register.AcceptTerms.Required", "Debe aceptar los Términos de uso para registrarse.")]
    public void TermsWording_NamesTheTermsOfUse(string culture, string key, string expected) =>
        Shared.GetString(key, CultureInfo.GetCultureInfo(culture)).Should().Be(expected);

    [Theory]
    [InlineData("", "Terms of Service")]
    [InlineData("es", "Términos del servicio")]
    public void NoSharedValue_UsesTheOtherName(string culture, string otherName)
    {
        var set = Shared.GetResourceSet(CultureInfo.GetCultureInfo(culture), createIfNotExists: true, tryParents: false);
        set.Should().NotBeNull("the resources of this culture must ship with the UI assembly");

        set!.Cast<DictionaryEntry>()
            .Where(e => ((string)e.Value!).Contains(otherName, StringComparison.OrdinalIgnoreCase))
            .Select(e => (string)e.Key)
            .Should().BeEmpty("the document has one name");
    }
}
