using MMCA.Common.Tests.Shared.Text;
using MMCA.Common.Text;

namespace MMCA.Common.AI.Tests.Text;

/// <summary>
/// The AI package's own compiled copy of the invisible-character rule
/// (<c>Source/Build/Text/InvisibleText.cs</c>, linked into this package and into
/// <c>MMCA.Common.Mcp</c>), held to the shared corpus the MCP copy runs through <c>McpHiddenTextTests</c>.
/// </summary>
public sealed class InvisibleTextTests
{
    [Theory]
    [MemberData(nameof(InvisibleTextCorpus.Invisible), MemberType = typeof(InvisibleTextCorpus))]
    public void Strip_RemovesTheInvisibleCharacter(string name, string invisible)
    {
        InvisibleText.Strip($"Ada{invisible} Lovelace{invisible}").Should().Be("Ada Lovelace", because: $"a {name} is invisible");
        InvisibleText.Find($"Bio{invisible}").Should().ContainSingle().Which.Index.Should().Be(3);
    }

    [Theory]
    [MemberData(nameof(InvisibleTextCorpus.Stripped), MemberType = typeof(InvisibleTextCorpus))]
    public void Strip_KeepsOnlyOnePresentationSelectorAfterAnEmoji(string name, string input, string expected)
    {
        InvisibleText.Strip(input).Should().Be(expected, because: name);
        InvisibleText.Find(expected).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(InvisibleTextCorpus.Clean), MemberType = typeof(InvisibleTextCorpus))]
    public void Strip_ReturnsCleanTextAsTheSameInstance(string text)
    {
        InvisibleText.Strip(text).Should().BeSameAs(text);
        InvisibleText.Find(text).Should().BeEmpty();
    }

    [Theory]
    [InlineData("\u200B", nameof(InvisibleText.InvisibleKind.FormatCharacter))]
    [InlineData("\U000E0041", nameof(InvisibleText.InvisibleKind.TagCharacter))]
    [InlineData("\uFE01", nameof(InvisibleText.InvisibleKind.VariationSelector))]
    [InlineData("\U000E0100", nameof(InvisibleText.InvisibleKind.VariationSelector))]
    public void Find_NamesTheKind(string invisible, string kind) =>
        InvisibleText.Find("x" + invisible).Should().ContainSingle().Which.Kind.ToString().Should().Be(kind);
}
