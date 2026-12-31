using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.UI.Components.Forms;

/// <summary>
/// Finds the postal region somebody means while they type into <see cref="UsStateSelect"/>, by its name
/// ("New York") or its two-letter code ("NY").
/// </summary>
internal static class UsStateTypeAhead
{
    /// <summary>The code of the region <paramref name="typed"/> stands for so far.</summary>
    /// <param name="typed">Everything typed without a pause, spaces included.</param>
    /// <param name="currentCode">The code selected now, or <see langword="null"/>.</param>
    /// <returns>The code, or <see langword="null"/> when nothing matches and the selection should stay.</returns>
    /// <remarks>
    /// One letter goes to the next name that starts with it, and the same letter again to the one after,
    /// the way a native list box behaves. From the second letter a complete code wins over a name, so
    /// "MA" is Massachusetts, and a third letter turns the search back to names ("Mai" is Maine).
    /// </remarks>
    public static string? Find(string typed, string? currentCode)
    {
        var text = typed.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        var regions = UsPostalRegions.All;
        if (text.Length > 1)
        {
            var match = regions.FirstOrDefault(region => string.Equals(region.Code, text, StringComparison.OrdinalIgnoreCase))
                ?? regions.FirstOrDefault(region => region.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match.Code;
            }

            if (text.Any(letter => char.ToUpperInvariant(letter) != char.ToUpperInvariant(text[0])))
            {
                return null;
            }
        }

        return NextStartingWith(text[..1], currentCode);
    }

    private static string? NextStartingWith(string letter, string? currentCode)
    {
        var candidates = UsPostalRegions.All
            .Where(region => region.Name.StartsWith(letter, StringComparison.OrdinalIgnoreCase))
            .Select(region => region.Code)
            .ToList();

        // Past the last one, or from a selection with another letter, the first one is next.
        var current = candidates.FindIndex(code => string.Equals(code, currentCode, StringComparison.OrdinalIgnoreCase));
        return candidates.Count == 0 ? null : candidates[(current + 1) % candidates.Count];
    }
}
