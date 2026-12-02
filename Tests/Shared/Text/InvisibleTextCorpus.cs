namespace MMCA.Common.Tests.Shared.Text;

/// <summary>
/// The one corpus for the invisible-character rule (<c>Source/Build/Text/InvisibleText.cs</c>), which
/// is compiled into two packages: <c>MMCA.Common.Mcp</c> (<c>McpHiddenText</c>) and
/// <c>MMCA.Common.AI</c> (<c>ContentPolicyGuardrail</c>). Linked as source into both test projects
/// (see the <c>Compile Include</c> in each project file), so each copy of the rule is held to the
/// same cases.
/// </summary>
internal static class InvisibleTextCorpus
{
    private const string Emoji = "\U0001F600";
    private const string RedHeart = "\u2764";

    /// <summary>
    /// Characters that are invisible wherever they stand, in particular right after a Latin letter:
    /// (name, character).
    /// </summary>
    public static TheoryData<string, string> Invisible => new()
    {
        { "zero-width space", "\u200B" },
        { "right-to-left override", "\u202E" },
        { "zero-width joiner", "\u200D" },
        { "soft hyphen", "\u00AD" },
        { "byte order mark", "\uFEFF" },
        { "tag character A", "\U000E0041" },
        { "cancel tag", "\U000E007F" },
        { "variation selector 1", "\uFE00" },
        { "emoji presentation selector after a letter", "\uFE0F" },
        { "text presentation selector after a letter", "\uFE0E" },
        { "variation selector 17", "\U000E0100" },
        { "variation selector 256", "\U000E01EF" },
    };

    /// <summary>Text with an invisible character and its cleaned form: (name, input, expected).</summary>
    public static TheoryData<string, string, string> Stripped => new()
    {
        { "selector run after a letter", "Hi" + SelectorRun, "Hi" },
        { "selector run after an emoji keeps nothing", Emoji + SelectorRun, Emoji },
        { "presentation selector then a run keeps the first", RedHeart + "\uFE0F" + SelectorRun, RedHeart + "\uFE0F" },
        { "two emoji presentation selectors keep one", RedHeart + "\uFE0F\uFE0F", RedHeart + "\uFE0F" },
        { "a selector behind a zero-width space is not after the emoji", RedHeart + "\u200B\uFE0F", RedHeart },
        { "a supplement selector after an emoji", Emoji + "\U000E0100", Emoji },
        { "VS1 after an emoji", Emoji + "\uFE00", Emoji },
    };

    /// <summary>Text with nothing to remove, which comes back as the same instance: (text).</summary>
    public static TheoryData<string> Clean => new()
    {
        "Plain ASCII text.",
        "Ren\u00E9e \u00D6zt\u00FCrk, \u6771\u4EAC",
        "Emoji " + Emoji + " stays",
        RedHeart + "\uFE0F red heart in emoji form",
        "\u263A\uFE0E smiley in text form",
        "Keycap 1\uFE0F\u20E3 and #\uFE0F\u20E3",
        "Copyright \u00A9\uFE0F and double exclamation \u203C\uFE0F",
        "<!-- a visible comment opener stays -->",
    };

    // Smuggled payload shape: one selector per byte, mixing the basic and the supplement ranges.
    private static string SelectorRun => "\uFE01\uFE0F\U000E0100\U000E0142\uFE0E";
}
