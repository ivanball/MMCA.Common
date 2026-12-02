using AwesomeAssertions;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;

namespace MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands;

/// <summary>
/// The internal-command twin of the outbox type cache (M183): only a successful resolution is
/// cached, consistent with OutboxMessage. Defensive here: the processor dead-letters a row with an
/// unresolvable type on its first attempt (ADR-114), so the pin is that no null is cached.
/// </summary>
public sealed class InternalCommandMessageTypeCacheTests
{
    [Fact]
    public void DeserializeCommand_DoesNotCacheAnUnresolvableName()
    {
        const string neverDeclared = "MMCA.Tests.Never.Declared.Command.v1";

        new InternalCommandMessage { CommandType = neverDeclared, Payload = "{}" }.DeserializeCommand().Should().BeNull();

        InternalCommandMessage.IsCommandTypeCached(neverDeclared).Should().BeFalse(
            "a cached null would turn every later attempt into a guaranteed failure for a late-loading assembly");
    }

    // -- EVT-101: a stored name naming a type that is not an internal command is unresolvable --
    [Fact]
    public void DeserializeCommand_NameOfANonCommandType_ReturnsNullAndIsNotCached()
    {
        var foreignType = typeof(UriBuilder).AssemblyQualifiedName!;

        new InternalCommandMessage { CommandType = foreignType, Payload = """{"Host":"example.invalid"}""" }
            .DeserializeCommand().Should().BeNull("the payload must never be materialized into a type outside the contract");

        InternalCommandMessage.IsCommandTypeCached(foreignType).Should().BeFalse(
            "an out-of-contract resolution is a failure, and a failure is never cached");
    }
}
