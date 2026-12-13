using Microsoft.Extensions.Logging;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Governance.Telemetry;

/// <summary>
/// Run 24 F8: a <c>[LoggerMessage]</c> template's <c>{EventId}</c> is overwritten by the logger's own
/// EventId, so the rule <see cref="ArchitectureRules.LogTemplatesAvoidReservedPropertyNames"/> fails on
/// it. The rule runs over the framework's own assemblies here and, through
/// <see cref="NamingConventionTestsBase"/>, over every consumer's.
/// </summary>
public sealed class LogTemplateReservedNameTests
{
    [Fact]
    public void FrameworkLogTemplates_UseNoReservedPropertyName()
    {
        var act = () => ArchitectureRules.LogTemplatesAvoidReservedPropertyNames(new CommonArchitectureMap());

        act.Should().NotThrow();
    }

    [Fact]
    public void ReservedPropertyNames_AreFlagged_InAnyCaseAndWithAnOperator()
    {
        var act = () => ArchitectureRules.LogTemplatesAvoidReservedPropertyNames(new FixtureMap(typeof(ShapeReservedLogTemplates).Assembly));

        var message = act.Should().Throw<XunitException>().Which.Message;
        message.Should().Contain($"{typeof(ShapeReservedLogTemplates).FullName}.LogPlain uses {{EventId}}");
        message.Should().Contain($"{typeof(ShapeReservedLogTemplates).FullName}.LogLowerCase uses {{eventId}}");
        message.Should().Contain($"{typeof(ShapeReservedLogTemplates).FullName}.LogDestructured uses {{EventId}}");
        message.Should().NotContain("LogNamedForItsDomain", "a domain-named id is compliant");
        message.Should().NotContain("LogEventType", "a longer name that starts with EventId's letters is not the reserved one");
    }

    /// <summary>A map over this test assembly alone, declared as a framework Application layer.</summary>
    private sealed class FixtureMap(Assembly assembly) : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
            [new(string.Empty, Layer.Application, assembly, "MMCA.Common.Application")];
    }
}

/// <summary>One <c>[LoggerMessage]</c> per way of naming, or avoiding, the reserved <c>EventId</c>.</summary>
internal static partial class ShapeReservedLogTemplates
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Event {EventId} published")]
    internal static partial void LogPlain(ILogger logger, int eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Event {eventId} published")]
    internal static partial void LogLowerCase(ILogger logger, int eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Event {@EventId} published")]
    internal static partial void LogDestructured(ILogger logger, int eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Event {ConferenceEventId} published")]
    internal static partial void LogNamedForItsDomain(ILogger logger, int conferenceEventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Event {EventType} {EventIdentifier} published")]
    internal static partial void LogEventType(ILogger logger, string eventType, int eventIdentifier);
}
