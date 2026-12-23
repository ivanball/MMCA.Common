using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using MMCA.Common.UI.Resources;
using MudBlazor;

namespace MMCA.Common.UI.Tests.Globalization;

/// <summary>
/// Every text the referenced MudBlazor version can show has a Spanish translation (ADR-027). An
/// untranslated key falls back to MudBlazor's English string by design, so a missing one is invisible
/// at build time and shows as English on a Spanish page. A MudBlazor bump that adds a key fails here.
/// </summary>
public sealed partial class MudTranslationsKeyCoverageTests
{
    /// <summary>Far under the real count; it only proves the MudBlazor resource was found and read.</summary>
    private const int MinimumMudBlazorKeys = 100;

    private static readonly Dictionary<string, string> BuiltIn =
        Read(new ResourceManager("MudBlazor.Resources.LanguageResource", typeof(MudLocalizer).Assembly), CultureInfo.InvariantCulture);

    private static readonly Dictionary<string, string> Spanish =
        Read(new ResourceManager(typeof(MudTranslations)), CultureInfo.GetCultureInfo("es"));

    [Fact]
    public void EveryMudBlazorKey_HasASpanishTranslation()
    {
        BuiltIn.Should().HaveCountGreaterThan(MinimumMudBlazorKeys);

        var missing = BuiltIn.Keys
            .Where(key => !Spanish.TryGetValue(key, out var text) || string.IsNullOrWhiteSpace(text))
            .Order(StringComparer.Ordinal)
            .ToList();

        missing.Should().BeEmpty(
            $"MudTranslations.es.resx must translate all {BuiltIn.Count} MudBlazor texts, but {missing.Count} are missing: {string.Join(", ", missing)}");
    }

    [Fact]
    public void EverySpanishTranslation_KeepsThePlaceholdersOfItsMudBlazorText()
    {
        var mismatched = Spanish
            .Where(pair => BuiltIn.TryGetValue(pair.Key, out var english) && !Placeholders(english).SetEquals(Placeholders(pair.Value)))
            .Select(pair => pair.Key)
            .ToList();

        mismatched.Should().BeEmpty("MudBlazor formats the text with the same arguments in every language");
    }

    private static HashSet<string> Placeholders(string text) =>
        [.. Placeholder.Matches(text).Select(match => match.Value)];

    private static Dictionary<string, string> Read(ResourceManager resources, CultureInfo culture)
    {
        // tryParents: false, so a key present only in the English base file counts as missing.
        var set = resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)
            ?? throw new InvalidOperationException($"{resources.BaseName} has no '{culture.Name}' resources.");
        return set.Cast<DictionaryEntry>().ToDictionary(
            entry => (string)entry.Key,
            entry => entry.Value as string ?? string.Empty,
            StringComparer.Ordinal);
    }

    [GeneratedRegex(@"\{\d+\}", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Placeholder { get; }
}
