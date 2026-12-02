using MMCA.Common.Architecture.Tests.PiiInventoryFixtures;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Governance.Privacy;

/// <summary>
/// Fixture coverage for the name-based <c>[Pii]</c> marking facts of <see cref="PiiConventionTestsBase"/>:
/// an unmarked personal-data member fails even on a type that is not <c>IAnonymizable</c> (the shape no
/// other PII fact reaches), an allow-listed one passes, a stale allow-list entry fails, the name lists
/// and the scanned population are virtual, and the non-vacuity floor bites. The probe subclasses are
/// private so xUnit does not collect their inherited facts as tests of their own.
/// </summary>
public sealed class PiiMarkingRuleTests
{
    private static readonly string LeaderboardDisplayNameKey = $"{typeof(LeaderboardEntry).FullName}.{nameof(LeaderboardEntry.DisplayName)}";

    [Fact]
    public void UnmarkedPersonalData_OnANonAnonymizableType_Fails()
    {
        var act = () => new Probe([typeof(LeaderboardEntry)]).PersonalDataMembers_ShouldCarry_PiiAttribute();

        act.Should().Throw<XunitException>().Which.Message.Should().Contain(LeaderboardDisplayNameKey);
    }

    [Fact]
    public void MarkedPersonalData_AndNonPersonalNames_Pass()
    {
        var act = () => new Probe([typeof(FixturePiiSubject), typeof(Product)]).PersonalDataMembers_ShouldCarry_PiiAttribute();

        act.Should().NotThrow("[Pii] members pass, and a bare Name or a non-string member is not judged");
    }

    [Fact]
    public void AllowListedMember_Passes()
    {
        var allowList = new Dictionary<string, string> { [LeaderboardDisplayNameKey] = "published opt-in name" };

        var act = () => new Probe([typeof(LeaderboardEntry)], allowList).PersonalDataMembers_ShouldCarry_PiiAttribute();

        act.Should().NotThrow();
    }

    [Fact]
    public void StaleAllowListEntry_Fails()
    {
        var allowList = new Dictionary<string, string> { [$"{typeof(FixturePiiSubject).FullName}.{nameof(FixturePiiSubject.Email)}"] = "no longer unmarked" };

        var act = () => new Probe([typeof(FixturePiiSubject)], allowList).PersonalDataMembers_ShouldCarry_PiiAttribute();

        act.Should().Throw<XunitException>().Which.Message.Should().Contain("names no unmarked personal-data member");
    }

    [Fact]
    public void NameFragments_AreVirtual()
    {
        var act = () => new Probe([typeof(Product)], nameSuffixes: ["Nickname"]).PersonalDataMembers_ShouldCarry_PiiAttribute();

        act.Should().Throw<XunitException>().Which.Message.Should().Contain($"{nameof(Product)}.{nameof(Product.OwnerNickname)}");
    }

    [Fact]
    public void FloorAboveTheDiscoveredCount_FailsTheNonVacuityGuard()
    {
        var act = () => new Probe([typeof(FixturePiiSubject)], minimum: 3).PersonalDataMembers_AreDiscovered_GateIsNotVacuous();

        act.Should().Throw<XunitException>().Which.Message.Should().Contain("personal-data members");
    }

    [Fact]
    public void FloorAtTheDiscoveredCount_Passes()
    {
        var act = () => new Probe([typeof(FixturePiiSubject)], minimum: 2).PersonalDataMembers_AreDiscovered_GateIsNotVacuous();

        act.Should().NotThrow("FixturePiiSubject (the inventoried PII fixture) holds exactly two personal-data strings, Email and Phone");
    }

    internal sealed class LeaderboardEntry
    {
        public string DisplayName { get; set; } = string.Empty;

        public int Points { get; set; }
    }

    internal sealed class Product
    {
        public string Name { get; set; } = string.Empty;

        public int EmailCount { get; set; }

        public string OwnerNickname { get; set; } = string.Empty;
    }

    private sealed class Probe(
        IEnumerable<Type> types,
        IReadOnlyDictionary<string, string>? allowList = null,
        IReadOnlyCollection<string>? nameSuffixes = null,
        int minimum = 0) : PiiConventionTestsBase
    {
        protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();

        protected override IEnumerable<Type> PersonalDataTypes => types;

        protected override IReadOnlyDictionary<string, string> UnmarkedPersonalDataAllowList =>
            allowList ?? base.UnmarkedPersonalDataAllowList;

        protected override IReadOnlyCollection<string> PersonalDataNameSuffixes =>
            nameSuffixes ?? base.PersonalDataNameSuffixes;

        protected override int MinimumPersonalDataMembers => minimum;
    }
}
