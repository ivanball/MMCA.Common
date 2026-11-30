using AwesomeAssertions;
using MMCA.Common.Application.DomainEvents;

namespace MMCA.Common.Application.Tests.DomainEvents;

/// <summary>
/// The consumer half of the per-handler inbox key (ADR-021): the declared
/// <see cref="InboxConsumerNameAttribute"/> wins, and without it the handler's full type name is used.
/// </summary>
public sealed class InboxConsumerTests
{
    [Fact]
    public void NameOf_AHandlerWithTheAttribute_IsTheDeclaredName_NotTheTypeName() =>
        InboxConsumer.NameOf(typeof(DeclaredNameHandler)).Should().Be(
            "Tests.Inbox.Declared",
            "the declared name is what keeps the key stable when the class is renamed or moved");

    [Fact]
    public void NameOf_AHandlerWithoutTheAttribute_IsItsFullTypeName() =>
        InboxConsumer.NameOf(typeof(UndeclaredHandler)).Should().Be(typeof(UndeclaredHandler).FullName);

    [Fact]
    public void NameOf_TheAttributeIsNotInherited() =>
        InboxConsumer.NameOf(typeof(DerivedFromDeclaredHandler)).Should().Be(
            typeof(DerivedFromDeclaredHandler).FullName,
            "a derived handler is a different consumer; inheriting its base's name would make the two share one inbox key");

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Attribute_RejectsABlankName(string name)
    {
        // A blank name would read as a legacy row, which means "every handler already ran".
        var act = () => new InboxConsumerNameAttribute(name);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Attribute_RejectsANameWiderThanTheColumn()
    {
        var act = () => new InboxConsumerNameAttribute(new string('x', InboxConsumerNameAttribute.MaxLength + 1));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [InboxConsumerName("Tests.Inbox.Declared")]
    private class DeclaredNameHandler;

    private sealed class UndeclaredHandler;

    private sealed class DerivedFromDeclaredHandler : DeclaredNameHandler;
}
