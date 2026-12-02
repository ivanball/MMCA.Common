using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace MMCA.Common.Text;

/// <summary>
/// The one rule for text a model reads but a reviewer does not see: a tag character (U+E0000 to
/// U+E007F), a Unicode format character (category Cf: zero-width characters, bidi controls, the
/// soft hyphen, the byte order mark) and a variation selector that is not an ordinary emoji
/// presentation selector.
/// </summary>
/// <remarks>
/// <para>
/// <b>Variation selectors.</b> The supplement selectors (U+E0100 to U+E01EF) are always invisible.
/// A basic selector (U+FE00 to U+FE0F) is visible only when it is the text (U+FE0E) or emoji
/// (U+FE0F) presentation selector and it directly follows an emoji base, so an ordinary emoji such
/// as a red heart or a keycap keeps its look. Every other basic selector is invisible: one not after
/// an emoji base, any of VS1 to VS14, and the second and later selector of a run. A run of selectors
/// after one visible character is how arbitrary bytes are smuggled past a reader (variation-selector
/// smuggling), and this rule leaves at most one selector, from a choice of two, after any character.
/// </para>
/// <para>
/// One source file, compiled as an internal type into each package that guards model-facing text:
/// <c>MMCA.Common.Mcp</c> (<c>McpHiddenText</c>, tool descriptions and tool results) and
/// <c>MMCA.Common.AI</c> (<c>ContentPolicyGuardrail</c>, which matches its prompt-injection markers on
/// the text with these characters removed), each through a <c>Compile Include ... Link</c> in its
/// project file. A linked source keeps the AI package free of any MMCA reference (ADR-120). Both
/// copies run the one test corpus in <c>Tests/Shared/Text/InvisibleTextCorpus.cs</c>.
/// </para>
/// </remarks>
internal static class InvisibleText
{
    /// <summary>Why a character counts as invisible.</summary>
    internal enum InvisibleKind
    {
        /// <summary>A visible character.</summary>
        None,

        /// <summary>A tag character (U+E0000 to U+E007F).</summary>
        TagCharacter,

        /// <summary>A Unicode format character (category Cf).</summary>
        FormatCharacter,

        /// <summary>A variation selector other than one presentation selector after an emoji base.</summary>
        VariationSelector,
    }

    /// <summary>Returns every invisible character in <paramref name="text"/>, in order; empty when clean.</summary>
    /// <param name="text">The text to inspect.</param>
    /// <returns>Each invisible character with its UTF-16 position and kind.</returns>
    internal static IReadOnlyList<InvisibleRune> Find(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        List<InvisibleRune> found = [];
        var index = 0;
        Rune? previous = null;
        foreach (var rune in text.EnumerateRunes())
        {
            var kind = Classify(rune, previous);
            if (kind != InvisibleKind.None)
            {
                found.Add(new InvisibleRune(index, rune, kind));
            }

            index += rune.Utf16SequenceLength;
            previous = rune;
        }

        return found;
    }

    /// <summary>
    /// Returns <paramref name="text"/> without its invisible characters, everything else verbatim.
    /// The same instance comes back when there is nothing to remove.
    /// </summary>
    /// <param name="text">The text to clean.</param>
    /// <returns>The cleaned text; <see langword="null"/> or empty input is returned unchanged.</returns>
    internal static string? Strip(string? text)
    {
        if (string.IsNullOrEmpty(text) || Find(text).Count == 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        Span<char> buffer = stackalloc char[2];
        Rune? previous = null;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Classify(rune, previous) == InvisibleKind.None)
            {
                builder.Append(buffer[..rune.EncodeToUtf16(buffer)]);
            }

            previous = rune;
        }

        return builder.ToString();
    }

    // The previous rune is the one before this one in the ORIGINAL text, whether or not it is kept,
    // so a presentation selector that follows another selector or a zero-width character is not
    // "after an emoji base" even though the emoji is the last character kept.
    private static InvisibleKind Classify(Rune rune, Rune? previous)
    {
        if (rune.Value is >= 0xE0000 and <= 0xE007F)
        {
            return InvisibleKind.TagCharacter;
        }

        if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
        {
            return InvisibleKind.FormatCharacter;
        }

        return IsVariationSelector(rune) && !IsPresentationSelectorAfterEmoji(rune, previous)
            ? InvisibleKind.VariationSelector
            : InvisibleKind.None;
    }

    private static bool IsVariationSelector(Rune rune) =>
        rune.Value is >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF;

    private static bool IsPresentationSelectorAfterEmoji(Rune rune, Rune? previous) =>
        rune.Value is 0xFE0E or 0xFE0F && previous is { } before && IsEmojiBase(before);

    // No emoji property ships with .NET, so this is a superset of the emoji bases that take a
    // presentation selector: every non-ASCII symbol (So, Sm), the keycap bases (#, *, 0-9) and the
    // four punctuation emoji. Over-matching keeps one selector after a symbol that has no emoji form,
    // which renders as nothing and carries no payload; under-matching would only cost an emoji its
    // colour form.
    private static bool IsEmojiBase(Rune rune) =>
        IsKeycapOrPunctuationEmoji(rune.Value)
        || rune.Value > 0x7F && Rune.GetUnicodeCategory(rune) is UnicodeCategory.OtherSymbol or UnicodeCategory.MathSymbol;

    private static bool IsKeycapOrPunctuationEmoji(int value) =>
        value is '#' or '*' or >= '0' and <= '9' or 0x203C or 0x2049 or 0x3030 or 0x303D;

    /// <summary>One invisible character found in a text.</summary>
    /// <param name="Index">The UTF-16 position of the character.</param>
    /// <param name="Rune">The character.</param>
    /// <param name="Kind">Why it counts as invisible.</param>
    [StructLayout(LayoutKind.Auto)]
    internal readonly record struct InvisibleRune(int Index, Rune Rune, InvisibleKind Kind);
}
