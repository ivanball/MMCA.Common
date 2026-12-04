using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Governance.Cryptography;

/// <summary>
/// Self-tests for <see cref="CryptographyUsageTestsBase"/> (security spec 2026-12-03, B4): the base's
/// own fact, run over a map whose only layer is this test assembly, fails on a planted type that
/// references RSA (or another restricted primitive) outside the allowlist and names both the type and
/// the primitive; an allowlist entry exempts the type and its nested types; hashing and
/// <c>RandomNumberGenerator</c> are not restricted. The assembly holds other types too, so the
/// assertions read what the report names rather than whether it is empty.
/// </summary>
public sealed class CryptographyUsageRuleTests
{
    private const string FixtureNamespace = "MMCA.Common.Architecture.Tests.Governance.Cryptography";

    [Fact]
    public void PlantedRsaUserOutsideTheAllowlist_FailsNamingTheTypeAndThePrimitive()
    {
        var report = Report([]);

        report.Should().NotBeEmpty("a type outside the allowlist references RSA");
        report.Should().Contain(
            $"{FixtureNamespace}.{nameof(PlantedRsaSignerFixture)} references System.Security.Cryptography.RSA");
    }

    [Fact]
    public void PlantedRsaUser_WhenAllowlisted_IsNotReported() =>
        Report([$"{FixtureNamespace}.{nameof(PlantedRsaSignerFixture)}"])
            .Should().NotContain(nameof(PlantedRsaSignerFixture));

    [Fact]
    public void SymmetricPrimitives_AreReportedWithTheirNames()
    {
        var report = Report([]);

        report.Should().Contain(
            $"{FixtureNamespace}.{nameof(PlantedAesGcmFixture)} references System.Security.Cryptography.AesGcm");
        report.Should().Contain(
            $"{FixtureNamespace}.{nameof(PlantedHmacFixture)} references System.Security.Cryptography.HMACSHA256");
    }

    [Fact]
    public void CertificatePrivateKeyMember_IsReported() =>
        Report([]).Should().Contain(
            $"{FixtureNamespace}.{nameof(PlantedCertificateKeyFixture)} references X509Certificate2.CreateFromPemFile");

    [Fact]
    public void PrimitiveUsedOnlyInsideALambda_IsAttributedToTheTypeThatWroteIt() =>
        Report([]).Should().Contain(
            $"{FixtureNamespace}.{nameof(PlantedLambdaEcdsaFixture)} references System.Security.Cryptography.ECDsa",
            "a lambda body lives in a compiler-generated nested type and must still name its owner and the primitive");

    [Fact]
    public void HashingAndRandomNumbers_AreNotRestricted() =>
        Report([]).Should().NotContain(nameof(HashingOnlyFixture));

    [Fact]
    public void AllowlistEntry_CoversNestedTypes()
    {
        var unlisted = Report([]);
        unlisted.Should().Contain(
            $"{FixtureNamespace}.{nameof(AllowlistedKeyOwnerFixture)} references System.Security.Cryptography.RSA");
        unlisted.Should().Contain(
            $"{FixtureNamespace}.{nameof(AllowlistedKeyOwnerFixture)}+{nameof(AllowlistedKeyOwnerFixture.NestedEcdsaUser)} references System.Security.Cryptography.ECDsa",
            "without the entry the nested type is reported on its own");

        Report([$"{FixtureNamespace}.{nameof(AllowlistedKeyOwnerFixture)}"])
            .Should().NotContain(nameof(AllowlistedKeyOwnerFixture), "an entry also covers the types nested in it");
    }

    /// <summary>The base fact's failure message over the fixture map, or empty when it passes.</summary>
    private static string Report(IReadOnlyCollection<string> allowed)
    {
        try
        {
            new PlantedCryptographyUsage(allowed).Cryptographic_primitives_are_referenced_only_by_allowlisted_types();
            return string.Empty;
        }
        catch (XunitException exception)
        {
            return exception.Message;
        }
    }

    /// <summary>The base under test, pointed at this assembly with a caller-chosen allowlist.</summary>
    private sealed class PlantedCryptographyUsage(IReadOnlyCollection<string> allowed) : CryptographyUsageTestsBase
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
            Framework(Layer.Domain, typeof(PlantedRsaSignerFixture).Assembly),
        ];
    }
}
