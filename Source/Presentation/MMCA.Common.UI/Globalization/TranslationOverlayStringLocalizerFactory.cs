using System.Globalization;
using Microsoft.Extensions.Localization;
using MMCA.Common.Shared.Globalization;

namespace MMCA.Common.UI.Globalization;

/// <summary>
/// An <see cref="IStringLocalizerFactory"/> decorator that lets a host translate a framework UI
/// resource into a culture the framework does not ship (ADR-027). For a resource type with at least one
/// <see cref="UiResourceTranslation"/>, the localizer consults the host's translations first, then the
/// framework's own resource; for every other type it returns the inner localizer unchanged.
/// </summary>
/// <remarks>
/// The host's translations are consulted only while the current UI culture's language is outside
/// <see cref="SupportedCultures.FrameworkCultures"/>, so an English or Spanish string always comes from
/// the framework, whatever the host's neutral resource holds.
/// </remarks>
/// <param name="inner">The factory being decorated.</param>
/// <param name="translations">Every registered translation.</param>
internal sealed class TranslationOverlayStringLocalizerFactory(
    IStringLocalizerFactory inner,
    IEnumerable<UiResourceTranslation> translations) : IStringLocalizerFactory
{
    private readonly IReadOnlyList<UiResourceTranslation> _translations = [.. translations];

    /// <inheritdoc />
    public IStringLocalizer Create(Type resourceSource)
    {
        var framework = inner.Create(resourceSource);
        var overlays = _translations
            .Where(t => t.FrameworkResource == resourceSource)
            .Select(t => inner.Create(t.Translations))
            .ToList();

        return overlays.Count == 0 ? framework : new TranslationOverlayStringLocalizer(overlays, framework);
    }

    /// <inheritdoc />
    public IStringLocalizer Create(string baseName, string location) => inner.Create(baseName, location);

    /// <summary>True when the current UI culture is one the framework does not translate itself.</summary>
    internal static bool IsAddedCulture()
    {
        // Compared by name, not CultureInfo data, so a WebAssembly head behaves like a server head.
        var current = CultureInfo.CurrentUICulture.Name;
        return current.Length > 0
            && !SupportedCultures.IsPseudoLocale(current)
            && !SupportedCultures.FrameworkCultures.Any(c =>
                string.Equals(LanguageOf(c), LanguageOf(current), StringComparison.OrdinalIgnoreCase));
    }

    private static string LanguageOf(string culture)
    {
        var separator = culture.IndexOf('-', StringComparison.Ordinal);
        return separator < 0 ? culture : culture[..separator];
    }

    /// <summary>The overlay: the host's translations first, the framework's resource as the fallback.</summary>
    private sealed class TranslationOverlayStringLocalizer(
        IReadOnlyList<IStringLocalizer> overlays,
        IStringLocalizer framework) : IStringLocalizer
    {
        public LocalizedString this[string name] => Resolve(overlay => overlay[name]) ?? framework[name];

        public LocalizedString this[string name, params object[] arguments] =>
            Resolve(overlay => overlay[name, arguments]) ?? framework[name, arguments];

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures)
        {
            var merged = framework.GetAllStrings(includeParentCultures)
                .ToDictionary(static s => s.Name, StringComparer.Ordinal);

            if (IsAddedCulture())
            {
                // Reverse order so the first registered translation wins, matching the indexer.
                foreach (var overlay in overlays.Reverse())
                {
                    foreach (var translated in overlay.GetAllStrings(includeParentCultures: false))
                    {
                        merged[translated.Name] = translated;
                    }
                }
            }

            return merged.Values;
        }

        private LocalizedString? Resolve(Func<IStringLocalizer, LocalizedString> lookup)
        {
            if (!IsAddedCulture())
            {
                return null;
            }

            foreach (var overlay in overlays)
            {
                var translated = lookup(overlay);
                if (!translated.ResourceNotFound)
                {
                    return translated;
                }
            }

            return null;
        }
    }
}
