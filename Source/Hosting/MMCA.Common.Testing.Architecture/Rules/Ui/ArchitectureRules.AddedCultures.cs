using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.Json;

namespace MMCA.Common.Testing.Architecture;

public static partial class ArchitectureRules
{
    /// <summary>
    /// Reads the culture lists a host configures under <c>Localization:SupportedCultures</c> from its
    /// settings files, merged across files in order of first appearance.
    /// </summary>
    /// <param name="repoRoot">The repository root.</param>
    /// <param name="settingsFiles">The host settings files (for example <c>appsettings.json</c>), relative to the repo root.</param>
    /// <returns>The configured culture names; empty when no file sets the key.</returns>
    /// <exception cref="FileNotFoundException">A listed file does not exist.</exception>
    public static IReadOnlyList<string> ReadConfiguredCultures(string repoRoot, IEnumerable<string> settingsFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentNullException.ThrowIfNull(settingsFiles);

        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        var cultures = new List<string>();

        foreach (var file in settingsFiles)
        {
            var path = Path.Combine(repoRoot, file);
            using var document = JsonDocument.Parse(File.ReadAllText(path), options);

            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("Localization", out var localization)
                && localization.ValueKind == JsonValueKind.Object
                && localization.TryGetProperty("SupportedCultures", out var list)
                && list.ValueKind == JsonValueKind.Array)
            {
                cultures.AddRange(list.EnumerateArray()
                    .Where(static e => e.ValueKind == JsonValueKind.String)
                    .Select(static e => e.GetString()!.Trim())
                    .Where(static c => c.Length > 0));
            }
        }

        return [.. cultures.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Fails when a culture a host adds is missing a translation of any framework resource key.
    /// </summary>
    /// <param name="addedCultures">The configured cultures outside the framework's own.</param>
    /// <param name="frameworkResourceTranslations">
    /// Each framework resource anchor the host renders (such as <c>ErrorResources</c>,
    /// <c>SharedResource</c>, <c>MudTranslations</c>) mapped to the host's resource anchors that translate
    /// it (registered through <c>AddErrorResources&lt;T&gt;</c> or <c>AddUiResourceTranslations&lt;,&gt;</c>).
    /// </param>
    /// <remarks>
    /// The framework's keys are read from the anchor's neutral resources; a translation is the
    /// non-blank value in any translating anchor's resources for exactly that culture (parents are not
    /// consulted, so the English neutral never counts as a translation).
    /// </remarks>
    public static void FrameworkResourcesAreTranslated(
        IReadOnlyCollection<string> addedCultures,
        IReadOnlyDictionary<Type, IReadOnlyCollection<Type>> frameworkResourceTranslations)
    {
        ArgumentNullException.ThrowIfNull(addedCultures);
        ArgumentNullException.ThrowIfNull(frameworkResourceTranslations);

        var violations = new List<string>();
        foreach (var (framework, translations) in frameworkResourceTranslations)
        {
            var keys = ResourceKeys(framework, CultureInfo.InvariantCulture);
            foreach (var culture in addedCultures)
            {
                var cultureInfo = CultureInfo.GetCultureInfo(culture);
                var translated = translations
                    .SelectMany(t => ResourceEntries(t, cultureInfo))
                    .Where(static e => !string.IsNullOrWhiteSpace(e.Value))
                    .Select(static e => e.Key)
                    .ToHashSet(StringComparer.Ordinal);

                violations.AddRange(keys
                    .Where(key => !translated.Contains(key))
                    .Select(key => $"  - {culture}: {framework.Name}.{key}"));
            }
        }

        ArchitectureAssert.NoViolations(
            violations.Order(StringComparer.Ordinal),
            "every culture the host adds must translate every key of each framework resource it renders; "
            + "add the keys to the host's translation .resx for that culture (English is only the fallback)");
    }

    /// <summary>The keys of a resource anchor's resources for one culture, without parent fallback.</summary>
    private static List<string> ResourceKeys(Type anchor, CultureInfo culture) =>
        [.. ResourceEntries(anchor, culture).Select(static e => e.Key)];

    /// <summary>The string entries of a resource anchor's resources for one culture, without parent fallback.</summary>
    private static List<KeyValuePair<string, string?>> ResourceEntries(Type anchor, CultureInfo culture)
    {
        var manager = new ResourceManager(anchor);
        ResourceSet? set;
        try
        {
            set = manager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
        }
        catch (MissingManifestResourceException)
        {
            return [];
        }

        if (set is null)
        {
            return [];
        }

        return [.. set.Cast<DictionaryEntry>()
            .Where(static e => e.Value is string)
            .Select(static e => new KeyValuePair<string, string?>((string)e.Key, (string?)e.Value))];
    }
}
