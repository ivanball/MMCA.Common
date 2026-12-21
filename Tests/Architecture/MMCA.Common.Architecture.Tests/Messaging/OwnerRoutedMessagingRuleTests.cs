using System.Text.RegularExpressions;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Messaging;

/// <summary>
/// Self-tests for <see cref="OwnerRoutedMessagingTestsBase"/> (gaps wave 2026-12-21, items 1 and 17,
/// ruling 2): a type that calls the owner-less <c>IEventBus.PublishAsync</c> or
/// <c>IInternalCommandScheduler.ScheduleAsync</c> (either overload, directly or from a lambda, a local
/// function or an async method) is reported by full name with the member and the way out
/// (<c>PublishForAsync&lt;TOwner&gt;</c> / <c>ScheduleForAsync&lt;TOwner&gt;</c>, or a reviewed entry);
/// a reviewed entry exempts its type, and a reviewed entry naming a type that makes no owner-less call
/// is itself reported as stale. The fixture map declares this test assembly as a MODULE layer, so it
/// is scanned whether the rule reads every layer or only the module layers.
/// </summary>
public sealed class OwnerRoutedMessagingRuleTests
{
    private const string FixtureNamespace = "MMCA.Common.Architecture.Tests.Messaging";
    private const string PublishWayOut = "PublishForAsync";
    private const string ScheduleWayOut = "ScheduleForAsync";

    // -- Owner-less publish, each overload --
    [Fact]
    public void OwnerlessPublishOfOneEvent_IsReportedNamingTheMemberAndTheWayOut() =>
        ShouldReport(Report([]), nameof(OwnerlessSinglePublishFixture), "PublishAsync", PublishWayOut);

    [Fact]
    public void OwnerlessPublishOfABatch_IsReportedNamingTheMemberAndTheWayOut() =>
        ShouldReport(Report([]), nameof(OwnerlessBatchPublishFixture), "PublishAsync", PublishWayOut);

    // -- Owner-less schedule, each overload --
    [Fact]
    public void OwnerlessScheduleAtAnInstant_IsReportedNamingTheMemberAndTheWayOut() =>
        ShouldReport(Report([]), nameof(OwnerlessScheduleAtFixture), "ScheduleAsync", ScheduleWayOut);

    [Fact]
    public void OwnerlessScheduleAfterADelay_IsReportedNamingTheMemberAndTheWayOut() =>
        ShouldReport(Report([]), nameof(OwnerlessScheduleAfterDelayFixture), "ScheduleAsync", ScheduleWayOut);

    // -- Only owner-routed calls: not reported (the scan must have run: a planted caller is reported) --
    [Fact]
    public void OwnerRoutedCallsOnly_AreNotReported()
    {
        var report = Report([]);

        ShouldReport(report, nameof(OwnerlessSinglePublishFixture), "PublishAsync", PublishWayOut);
        ShouldNotName(report, nameof(OwnerRoutedOnlyFixture), "it names the owner of every publish and every schedule");
    }

    // -- Calls the compiler moves elsewhere are attributed to the type that wrote them --
    [Fact]
    public void OwnerlessPublishInsideALambda_IsAttributedToTheWritingType() =>
        ShouldReport(Report([]), nameof(OwnerlessPublishInLambdaFixture), "PublishAsync", PublishWayOut);

    [Fact]
    public void OwnerlessScheduleInsideALocalFunction_IsAttributedToTheWritingType() =>
        ShouldReport(Report([]), nameof(OwnerlessScheduleInLocalFunctionFixture), "ScheduleAsync", ScheduleWayOut);

    [Fact]
    public void OwnerlessPublishInsideAnAsyncMethod_IsAttributedToTheWritingType() =>
        ShouldReport(Report([]), nameof(OwnerlessPublishInAsyncFixture), "PublishAsync", PublishWayOut);

    [Fact]
    public void CompilerGeneratedTypes_AreNeverReportedUnderTheirOwnNames()
    {
        var report = Report([]);

        ShouldReport(report, nameof(OwnerlessPublishInLambdaFixture), "PublishAsync", PublishWayOut);
        report.Should().NotContain("<>", "a closure or a state machine is reported as the type that wrote it");
        report.Should().NotContain("d__", "a state machine is reported as the type that wrote it");
    }

    // -- Reviewed entries --
    [Fact]
    public void OwnerlessCaller_IsReportedUntilListedAsReviewed()
    {
        ShouldReport(Report([]), nameof(ReviewedOwnerlessFixture), "PublishAsync", PublishWayOut);

        ShouldNotName(
            Report([$"{FixtureNamespace}.{nameof(ReviewedOwnerlessFixture)}"]),
            nameof(ReviewedOwnerlessFixture),
            "a reviewed entry exempts its type");
    }

    [Fact]
    public void ReviewedEntryForATypeMakingNoOwnerlessCall_IsReportedAsStale()
    {
        var report = Report([$"{FixtureNamespace}.{nameof(OwnerRoutedOnlyFixture)}"]);

        NamesType(report, nameof(OwnerRoutedOnlyFixture)).Should().BeTrue(
            "the entry names a type that makes no owner-less call, so the reviewed list holds a dead entry");
    }

    [Fact]
    public void ReviewedEntryForATypeThatDoesNotExist_IsReportedAsStale()
    {
        var report = Report([$"{FixtureNamespace}.NoSuchOwnerlessCallerFixture"]);

        NamesType(report, "NoSuchOwnerlessCallerFixture").Should().BeTrue(
            "a renamed or deleted type must not leave an entry that silently pre-approves a later type");
    }

    // -- A type that never touches either interface --
    [Fact]
    public void TypeTouchingNeitherInterface_IsNotReported()
    {
        var report = Report([]);

        ShouldReport(report, nameof(OwnerlessSinglePublishFixture), "PublishAsync", PublishWayOut);
        ShouldNotName(report, nameof(NoMessagingFixture), "it neither publishes nor schedules");
    }

    // -- Pins written after the code (follow-up round) --

    // A call through a variable typed as the concrete bus names the class as the callee's declaring type.
    [Fact]
    public void OwnerlessPublishThroughTheConcreteInProcessBus_IsReported() =>
        ShouldReport(Report([]), nameof(ConcreteInProcessBusFixture), "PublishAsync", PublishWayOut);

    [Fact]
    public void OwnerlessPublishThroughTheConcreteBrokerBus_IsReported() =>
        ShouldReport(Report([]), nameof(ConcreteBrokerBusFixture), "PublishAsync", PublishWayOut);

    [Fact]
    public void SeveralOwnerlessCallSitesOfOneMember_AreReportedOnOneLine()
    {
        var report = Report([]);

        ShouldReport(report, nameof(RepeatedOwnerlessPublishFixture), "PublishAsync", PublishWayOut);
        var token = new Regex(TypeToken(nameof(RepeatedOwnerlessPublishFixture)), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        report.Split('\n').Count(line => token.IsMatch(line)).Should().Be(
            1,
            "three call sites of one member, through two overloads, are one finding for that member");
    }

    // Over a map with no modules every layer is read, MMCA.Common.Application included: the two
    // interfaces' own default members call the owner-less members, and must not be reported.
    [Fact]
    public void OverAMapWithNoModules_TheTwoInterfacesAreNotReportedAsCallers()
    {
        var report = Report([], new NoModuleMapWithApplication());

        ShouldReport(report, nameof(OwnerlessSinglePublishFixture), "PublishAsync", PublishWayOut);
        CallerLine(typeof(IEventBus)).IsMatch(report).Should().BeFalse(
            "IEventBus's default PublishForAsync falls back to PublishAsync by design");
        CallerLine(typeof(MMCA.Common.Application.InternalCommands.IInternalCommandScheduler)).IsMatch(report).Should().BeFalse(
            "IInternalCommandScheduler's default ScheduleForAsync falls back to ScheduleAsync by design");
    }

    /// <summary>A report line that starts with the type's full name, as a violating caller's line does.</summary>
    private static Regex CallerLine(Type type) =>
        new($@"(?m)^\s*-\s*{Regex.Escape(type.FullName!)}(?![A-Za-z0-9_.+])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Asserts the report holds a line naming the fixture by full name and the owner-less member as a
    /// whole word, and that the report names the way out: the owner-routed member and a reviewed entry.
    /// </summary>
    private static void ShouldReport(string report, string fixture, string member, string wayOut)
    {
        var pattern = new Regex(
            $"{TypeToken(fixture)}.*(?<![A-Za-z0-9_]){Regex.Escape(member)}(?![A-Za-z0-9_])",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        report.Split('\n').Should().Contain(
            line => pattern.IsMatch(line),
            $"{fixture} calls the owner-less {member}, so the rule must report it by full name, naming the member");
        report.Should().Contain(wayOut, "the report names the owner-routed member to call instead");
        report.Should().ContainEquivalentOf("review", "the report names the other way out, a reviewed entry");
    }

    private static void ShouldNotName(string report, string fixture, string because) =>
        NamesType(report, fixture).Should().BeFalse($"{fixture} must not be reported: {because}");

    private static bool NamesType(string report, string fixture) =>
        new Regex(TypeToken(fixture), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).IsMatch(report);

    /// <summary>The fixture's full name as a whole token (not a prefix of a longer name, nor a nested type).</summary>
    private static string TypeToken(string fixture) =>
        $"(?<![A-Za-z0-9_.+]){Regex.Escape($"{FixtureNamespace}.{fixture}")}(?![A-Za-z0-9_+])";

    /// <summary>The base fact's failure message over the fixture map, or empty when it passes.</summary>
    private static string Report(IReadOnlyCollection<string> reviewed, IArchitectureMap? map = null)
    {
        try
        {
            new PlantedOwnerRoutedMessaging(reviewed, map ?? new FixtureAssemblyMap()).Publishes_and_schedules_name_the_entity_they_belong_with();
            return string.Empty;
        }
        catch (XunitException exception)
        {
            return exception.Message;
        }
    }

    /// <summary>The base under test over a fixture map, with a caller-chosen reviewed list.</summary>
    private sealed class PlantedOwnerRoutedMessaging(IReadOnlyCollection<string> reviewed, IArchitectureMap map) : OwnerRoutedMessagingTestsBase
    {
        protected override IArchitectureMap Map { get; } = map;

        protected override IReadOnlyCollection<string> ReviewedOwnerlessCallers { get; } = reviewed;
    }

    /// <summary>
    /// A map whose one MODULE Application layer is this test assembly, so the rule scans the fixtures
    /// whether it reads every layer or only the module layers.
    /// </summary>
    private sealed class FixtureAssemblyMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Fixtures";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            Module("Messaging", Layer.Application, typeof(OwnerlessSinglePublishFixture).Assembly),
        ];
    }

    /// <summary>
    /// A map that declares NO module: this test assembly as a framework layer, beside the real
    /// MMCA.Common.Application assembly that declares <see cref="IEventBus"/> and the scheduler
    /// interface, so every layer is read.
    /// </summary>
    private sealed class NoModuleMapWithApplication : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            Framework(Layer.Domain, typeof(OwnerlessSinglePublishFixture).Assembly),
            Framework(Layer.Application, typeof(IEventBus).Assembly),
        ];
    }
}
