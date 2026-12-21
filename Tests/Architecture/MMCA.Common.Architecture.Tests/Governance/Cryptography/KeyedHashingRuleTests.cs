using System.Text.RegularExpressions;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Governance.Cryptography;

/// <summary>
/// Self-tests for the keyed-hashing members of <see cref="CryptographyUsageTestsBase"/> (gaps wave
/// 2026-12-21, item 18): an HMAC computed through <c>IncrementalHash.CreateHMAC</c> or the
/// <c>CryptographicOperations</c> one-shots (<c>HmacData</c>, <c>HmacDataAsync</c>,
/// <c>TryHmacData</c>, and on net11 <c>VerifyHmac</c> and <c>VerifyHmacAsync</c>) holds a key exactly as <c>HMACSHA256</c> does, so a type outside the allowlist
/// that calls one is reported with a line naming the member. The keyless members of the same two types
/// (<c>IncrementalHash.CreateHash</c>, <c>CryptographicOperations.FixedTimeEquals</c>) stay free.
/// </summary>
public sealed class KeyedHashingRuleTests
{
    private const string FixtureNamespace = "MMCA.Common.Architecture.Tests.Governance.Cryptography";

    [Fact]
    public void IncrementalHashCreateHmac_OutsideTheAllowlist_IsReportedNamingTheMember() =>
        ShouldReport(Report([]), nameof(PlantedIncrementalHmacFixture), "CreateHMAC");

    [Fact]
    public void CryptographicOperationsHmacData_OutsideTheAllowlist_IsReportedNamingTheMember() =>
        ShouldReport(Report([]), nameof(PlantedHmacDataFixture), "HmacData");

    [Fact]
    public void CryptographicOperationsHmacDataAsync_OutsideTheAllowlist_IsReportedNamingTheMember() =>
        ShouldReport(Report([]), nameof(PlantedHmacDataAsyncFixture), "HmacDataAsync");

    [Fact]
    public void CryptographicOperationsTryHmacData_OutsideTheAllowlist_IsReportedNamingTheMember() =>
        ShouldReport(Report([]), nameof(PlantedTryHmacDataFixture), "TryHmacData");

#if NET11_0_OR_GREATER
    [Fact]
    public void CryptographicOperationsVerifyHmac_OutsideTheAllowlist_IsReportedNamingTheMember() =>
        ShouldReport(Report([]), nameof(PlantedVerifyHmacFixture), "VerifyHmac");

    [Fact]
    public void CryptographicOperationsVerifyHmacAsync_OutsideTheAllowlist_IsReportedNamingTheMember() =>
        ShouldReport(Report([]), nameof(PlantedVerifyHmacAsyncFixture), "VerifyHmacAsync");
#endif

    [Fact]
    public void IncrementalHashCreateHash_IsNotRestricted() =>
        Report([]).Should().NotContain(nameof(IncrementalHashOnlyFixture), "a plain hash holds no key");

    [Fact]
    public void CryptographicOperationsFixedTimeEquals_IsNotRestricted() =>
        Report([]).Should().NotContain(nameof(FixedTimeEqualsOnlyFixture), "a constant-time comparison holds no key");

    [Fact]
    public void KeyedHashingUser_IsReportedUntilAllowlisted()
    {
        ShouldReport(Report([]), nameof(AllowlistedKeyedHashFixture), "CreateHMAC");

        Report([$"{FixtureNamespace}.{nameof(AllowlistedKeyedHashFixture)}"])
            .Should().NotContain(nameof(AllowlistedKeyedHashFixture), "the allowlist exempts a reviewed keyed-hashing user");
    }

    /// <summary>
    /// Asserts the report holds a line for the fixture that names the member as a whole word, so
    /// <c>HmacData</c> is not satisfied by <c>HmacDataAsync</c> or <c>TryHmacData</c>.
    /// </summary>
    private static void ShouldReport(string report, string fixture, string member)
    {
        var typePrefix = $"{FixtureNamespace}.{fixture} references ";
        var pattern = new Regex(
            $"{Regex.Escape(typePrefix)}.*(?<![A-Za-z0-9_]){Regex.Escape(member)}(?![A-Za-z0-9_])",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        report.Split('\n').Should().Contain(
            line => pattern.IsMatch(line),
            $"{fixture} calls {member}, a keyed hashing member, from outside the allowlist, so the rule must report it naming the member");
    }

    /// <summary>The base fact's failure message over the fixture map, or empty when it passes.</summary>
    private static string Report(IReadOnlyCollection<string> allowed)
    {
        try
        {
            new PlantedKeyedHashingUsage(allowed).Cryptographic_primitives_are_referenced_only_by_allowlisted_types();
            return string.Empty;
        }
        catch (XunitException exception)
        {
            return exception.Message;
        }
    }

    /// <summary>The base under test over this test assembly, with a caller-chosen allowlist.</summary>
    private sealed class PlantedKeyedHashingUsage(IReadOnlyCollection<string> allowed) : CryptographyUsageTestsBase
    {
        protected override IArchitectureMap Map { get; } = new FixtureAssemblyMap();

        protected override IReadOnlyCollection<string> AllowedCryptographyUsers { get; } = allowed;
    }

    /// <summary>A map whose Domain layer is this test assembly, so the rule scans the fixtures.</summary>
    private sealed class FixtureAssemblyMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            Framework(Layer.Domain, typeof(PlantedIncrementalHmacFixture).Assembly),
        ];
    }
}
