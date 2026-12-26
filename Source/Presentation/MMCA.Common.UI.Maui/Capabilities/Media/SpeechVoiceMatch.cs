using System.Globalization;

namespace MMCA.Common.UI.Maui.Capabilities.Media;

/// <summary>
/// Picks the installed voice for a language. The platforms name a voice's language differently: Android
/// gives the bare language ("en") and the others a full tag ("en-US"), so the first part is compared too.
/// </summary>
internal static class SpeechVoiceMatch
{
    /// <summary>The voice for exactly <paramref name="culture"/>, else the first one in its language.</summary>
    /// <typeparam name="TVoice">The platform's voice type.</typeparam>
    /// <param name="voices">The installed voices.</param>
    /// <param name="languageOf">Reads a voice's language.</param>
    /// <param name="culture">The language to speak.</param>
    /// <returns>The voice, or <see langword="null"/> when none speaks the language.</returns>
    public static TVoice? Find<TVoice>(IEnumerable<TVoice> voices, Func<TVoice, string?> languageOf, CultureInfo culture)
        where TVoice : class
    {
        var installed = voices.ToList();
        return installed.FirstOrDefault(voice => Same(Tag(voice), culture.Name))
            ?? installed.FirstOrDefault(voice => Same(Tag(voice)?.Split('-')[0], culture.TwoLetterISOLanguageName));

        // Some engines write "en_US".
        string? Tag(TVoice voice) => languageOf(voice)?.Replace('_', '-');
    }

    private static bool Same(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
