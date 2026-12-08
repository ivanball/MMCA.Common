using System.Text.RegularExpressions;

namespace MMCA.Common.Shared.Globalization;

/// <summary>
/// The allowlist of supported UI cultures (ADR-027). The framework ships translations for
/// <see cref="FrameworkCultures"/>; a host widens the list through configuration
/// (<see cref="ConfigurationKey"/>), applied at startup by <c>AddInfrastructure</c> and
/// <c>AddUIShared</c>, and supplies the translations for any culture it adds (error codes through
/// <c>AddErrorResources&lt;TResource&gt;</c>, framework UI strings through
/// <c>AddUiResourceTranslations&lt;TFrameworkResource, TTranslations&gt;</c>), with English as the fallback.
/// Read by request localization, the culture switcher, and the preferred-culture guard
/// (<c>CommonInvariants.EnsurePreferredCultureIsValid</c>), so they cannot drift apart. The list is a
/// static source rather than a service because the domain invariant reads it without dependency
/// injection.
/// </summary>
public static partial class SupportedCultures
{
    /// <summary>The default culture, used when no cookie/profile/Accept-Language preference resolves.</summary>
    public const string Default = "en-US";

    /// <summary>
    /// The configuration key holding the host's culture list, a string array such as
    /// <c>["en-US", "es", "fr"]</c>. Absent or empty means <see cref="FrameworkCultures"/>.
    /// </summary>
    public const string ConfigurationKey = "Localization:SupportedCultures";

    /// <summary>
    /// The Windows-standard pseudo-localization locale (ADR-027 §8). Deliberately <b>not</b> part of
    /// <see cref="All"/>, so the translation-completeness fitness gate does not demand a
    /// <c>.qps-Ploc.resx</c> sibling for it. Wired into request localization, the culture-switch
    /// endpoint, and the culture switcher in <b>Development only</b>, where it runtime-transforms every
    /// resolved resource string (accents + padding + bracket sentinel) to surface hard-coded strings,
    /// truncation, and string concatenation without translating anything.
    /// </summary>
    public const string PseudoLocale = "qps-Ploc";

    /// <summary>
    /// The cultures the framework's own resources translate, default first. The framework's coverage
    /// gate is scoped to these; a culture a host adds is covered by the host's own gate.
    /// </summary>
    public static IReadOnlyList<string> FrameworkCultures { get; } = [Default, "es"];

    // Declared after FrameworkCultures: static initializers run in text order.
    private static IReadOnlyList<string> _all = FrameworkCultures;

    /// <summary>
    /// All supported cultures, default first: <see cref="FrameworkCultures"/> unless the host
    /// configured its own list (see <see cref="Configure"/>). Both the request-localization options and
    /// the culture switcher iterate this list.
    /// </summary>
    public static IReadOnlyList<string> All => Volatile.Read(ref _all);

    /// <summary>
    /// Sets the supported list from host configuration. Called at startup by the framework's
    /// registration calls; a host with no <see cref="ConfigurationKey"/> section keeps
    /// <see cref="FrameworkCultures"/>.
    /// </summary>
    /// <param name="cultures">
    /// The configured culture names. Null or empty restores <see cref="FrameworkCultures"/>. Blank
    /// entries are ignored; the rest must pass <see cref="Validate"/>.
    /// </param>
    /// <exception cref="ArgumentException">The list fails validation; the message names every problem.</exception>
    public static void Configure(IEnumerable<string?>? cultures)
    {
        var requested = (cultures ?? [])
            .Where(static c => !string.IsNullOrWhiteSpace(c))
            .Select(static c => c!.Trim())
            .ToList();

        if (requested.Count == 0)
        {
            Volatile.Write(ref _all, FrameworkCultures);
            return;
        }

        var problems = Validate(requested);
        if (problems.Count > 0)
        {
            throw new ArgumentException(
                $"{ConfigurationKey} is invalid: {string.Join("; ", problems)}.",
                nameof(cultures));
        }

        // Default first, the rest in configured order.
        IReadOnlyList<string> normalized =
        [
            Default,
            .. requested.Where(static c => !string.Equals(c, Default, StringComparison.OrdinalIgnoreCase)),
        ];
        Volatile.Write(ref _all, normalized);
    }

    /// <summary>
    /// Checks a configured culture list: every entry is a well-formed culture name (a 2-3 letter
    /// language with optional subtags), none is the pseudo locale or repeated, and the list contains
    /// <see cref="Default"/>, the language every framework resource falls back to.
    /// </summary>
    /// <param name="cultures">The trimmed, non-blank culture names.</param>
    /// <returns>One message per problem; empty when the list is valid.</returns>
    public static IReadOnlyList<string> Validate(IReadOnlyCollection<string> cultures)
    {
        ArgumentNullException.ThrowIfNull(cultures);

        var problems = new List<string>();

        problems.AddRange(cultures
            .Where(static c => !CultureName.IsMatch(c))
            .Select(static c => $"'{c}' is not a culture name"));

        problems.AddRange(cultures
            .Where(IsPseudoLocale)
            .Select(static c => $"'{c}' is the pseudo locale, which is enabled in Development only and never configured"));

        problems.AddRange(cultures
            .GroupBy(static c => c, StringComparer.OrdinalIgnoreCase)
            .Where(static g => g.Skip(1).Any())
            .Select(static g => $"'{g.Key}' is listed more than once"));

        if (!cultures.Contains(Default, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"the list must include '{Default}', the fallback for every resource");
        }

        return problems;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="culture"/> is a non-empty, supported culture
    /// (matched case-insensitively against <see cref="All"/>).
    /// </summary>
    /// <param name="culture">The culture name to validate (e.g. <c>"es"</c>).</param>
    public static bool IsSupported(string? culture) =>
        !string.IsNullOrWhiteSpace(culture)
        && All.Any(c => string.Equals(c, culture, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Resolves an arbitrary culture name to the closest supported culture: an exact
    /// <see cref="All"/> match wins, then a language match (so <c>"es-MX"</c> resolves to <c>"es"</c>),
    /// otherwise <see cref="Default"/>. Never returns <see cref="PseudoLocale"/>.
    /// <para>
    /// Web heads get this fallback for free from request localization's <c>Accept-Language</c>
    /// matching. It exists here for heads that resolve their own culture and have no request pipeline
    /// to lean on (MAUI Blazor Hybrid, which resolves against the device locale), so the two paths
    /// cannot drift.
    /// </para>
    /// </summary>
    /// <param name="culture">Any culture name, including a specific one not on the allowlist.</param>
    public static string ResolveClosest(string? culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return Default;
        }

        var all = All;
        var exact = all.FirstOrDefault(c => string.Equals(c, culture, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        var language = LanguageOf(culture);
        var byLanguage = all.FirstOrDefault(
            c => string.Equals(LanguageOf(c), language, StringComparison.OrdinalIgnoreCase));

        return byLanguage ?? Default;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="culture"/> is the pseudo-localization locale
    /// (<see cref="PseudoLocale"/>), matched case-insensitively.
    /// </summary>
    /// <param name="culture">The culture name to test (e.g. <c>CultureInfo.CurrentUICulture.Name</c>).</param>
    public static bool IsPseudoLocale(string? culture) =>
        string.Equals(culture, PseudoLocale, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The language subtag of a culture name (<c>"es-MX"</c> to <c>"es"</c>), without allocating for a
    /// neutral culture that is already just its language.
    /// </summary>
    private static string LanguageOf(string culture)
    {
        var separator = culture.IndexOf('-', StringComparison.Ordinal);
        return separator < 0 ? culture : culture[..separator];
    }

    // Syntax only, not CultureInfo: a WebAssembly or invariant-globalization host cannot resolve
    // culture data, and the list must validate identically on every head.
    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CultureName { get; }
}
