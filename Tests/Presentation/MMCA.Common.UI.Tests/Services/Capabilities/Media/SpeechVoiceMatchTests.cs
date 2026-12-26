using System.Globalization;
using AwesomeAssertions;
using MMCA.Common.UI.Maui.Capabilities.Media;

namespace MMCA.Common.UI.Tests.Services.Capabilities.Media;

/// <summary>
/// The voice that reads a page aloud speaks the page's language, however the platform names it: iOS, Mac
/// and Windows say "es-ES" where Android says "es".
/// </summary>
public sealed class SpeechVoiceMatchTests
{
    [Theory]
    [InlineData("es", "en-US,es-ES,es-MX", "es-ES")]
    [InlineData("es-MX", "en-US,es-ES,es-MX", "es-MX")]
    [InlineData("es-MX", "en_US,es_ES,es_MX", "es_MX")]
    [InlineData("es-AR", "en-US,es-ES", "es-ES")]
    [InlineData("es", "en,es", "es")]
    [InlineData("en", "est-EE,EN-us", "EN-us")]
    [InlineData("es", "en-US,est-EE", null)]
    [InlineData("es", "", null)]
    public void Find_PicksTheExactVoice_ThenOneInTheLanguage(string culture, string installed, string? expected) =>
        SpeechVoiceMatch.Find(installed.Split(','), static voice => voice, CultureInfo.GetCultureInfo(culture)).Should().Be(expected);

    [Fact]
    public void Find_SkipsAVoiceWithNoLanguage() =>
        SpeechVoiceMatch.Find([[], ["es-ES"]], static (string[] voice) => voice.FirstOrDefault(), CultureInfo.GetCultureInfo("es"))
            .Should().Equal("es-ES");
}
