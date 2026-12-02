using System.Globalization;
using MMCA.Common.Text;

namespace MMCA.Common.Mcp;

/// <summary>
/// Text a model reads but a reviewer does not see (R023): a Unicode format character (category Cf:
/// zero-width characters, bidi controls), a tag character (U+E0000 to U+E007F), a variation
/// selector other than one emoji presentation selector after an emoji (the carrier of
/// variation-selector smuggling) or an HTML comment opener. The endpoint runs <see cref="Find"/>
/// over every tool, parameter and server description at startup; a tool that returns third-party
/// text (a profile, an abstract, a comment) runs <see cref="Strip"/> over it before the text
/// reaches a client, so the same characters cannot ride in through a result.
/// </summary>
/// <remarks>
/// The character rule is the one <c>ContentPolicyGuardrail</c> in <c>MMCA.Common.AI</c> applies
/// before it matches its prompt-injection markers: one linked internal source,
/// <c>Source/Build/Text/InvisibleText.cs</c>, compiled into both packages.
/// </remarks>
public static class McpHiddenText
{
    private const string HtmlCommentOpener = "<!--";

    /// <summary>Returns one finding per hidden-text occurrence in <paramref name="text"/>; empty when clean.</summary>
    /// <param name="text">The text to inspect.</param>
    /// <returns>The findings, each naming the code point or the comment and its UTF-16 position.</returns>
    public static IReadOnlyList<string> Find(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        List<string> findings = [.. InvisibleText.Find(text).Select(Describe)];

        var comment = text.IndexOf(HtmlCommentOpener, StringComparison.Ordinal);
        while (comment >= 0)
        {
            findings.Add(string.Create(CultureInfo.InvariantCulture, $"HTML comment at {comment}"));
            comment = text.IndexOf(HtmlCommentOpener, comment + HtmlCommentOpener.Length, StringComparison.Ordinal);
        }

        return findings;
    }

    /// <summary>
    /// Returns <paramref name="text"/> without its invisible characters: every tag character, every
    /// Unicode format character (category Cf) and every variation selector except a single text or
    /// emoji presentation selector (U+FE0E, U+FE0F) directly after an emoji is removed, and
    /// everything else is kept verbatim. An HTML comment opener is left in place, because in a result
    /// it is visible text, not hidden text. Removing the Cf category also drops the zero-width
    /// joiner, so a joined emoji sequence renders as its separate parts: the price of never
    /// forwarding a character a reviewer cannot see.
    /// </summary>
    /// <param name="text">The text to clean.</param>
    /// <returns>The cleaned text; <see langword="null"/> or empty input is returned unchanged.</returns>
    public static string? Strip(string? text) => InvisibleText.Strip(text);

    private static string Describe(InvisibleText.InvisibleRune found)
    {
        var kind = found.Kind switch
        {
            InvisibleText.InvisibleKind.TagCharacter => "tag character",
            InvisibleText.InvisibleKind.VariationSelector => "variation selector",
            InvisibleText.InvisibleKind.FormatCharacter => "format character",
            InvisibleText.InvisibleKind.None => "visible character",
            _ => throw new ArgumentOutOfRangeException(nameof(found), found.Kind, message: null),
        };

        return string.Create(CultureInfo.InvariantCulture, $"{kind} U+{found.Rune.Value:X4} at {found.Index}");
    }
}
