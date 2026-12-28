using System.Collections;
using System.Globalization;
using System.Resources;
using AwesomeAssertions;
using MMCA.Common.UI.Resources;

namespace MMCA.Common.UI.Tests.Globalization;

/// <summary>
/// The texts of the second-factor removal (<c>Auth.RemoveTwoFactor.*</c>): each exists in English and in
/// Spanish, and no Spanish text is the English one left as it was.
/// </summary>
public sealed class RemoveTwoFactorResourceTests
{
    [Fact]
    public void EveryText_ExistsInEnglishAndSpanish()
    {
        var english = Texts(CultureInfo.InvariantCulture);
        var spanish = Texts(new CultureInfo("es"));

        english.Should().NotBeEmpty();
        spanish.Keys.Should().BeEquivalentTo(english.Keys);
        english.Values.Concat(spanish.Values).Should().OnlyContain(text => !string.IsNullOrWhiteSpace(text));
        spanish.Where(text => text.Value == english[text.Key]).Should().BeEmpty();
    }

    private static Dictionary<string, string> Texts(CultureInfo culture) =>
        new ResourceManager(typeof(SharedResource))
            .GetResourceSet(culture, createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>()
            .Where(entry => ((string)entry.Key).StartsWith("Auth.RemoveTwoFactor.", StringComparison.Ordinal))
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);
}
