using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Governance.Cryptography;

/// <summary>
/// Self-tests for <see cref="CryptographyUsageTestsBase"/> (security spec 2026-12-03, B4): the base's
/// own fact, run over a map whose only layer is this test assembly, fails on a planted type that
/// references RSA (or another restricted primitive) outside the allowlist and names both the type and
/// the primitive; an allowlist entry exempts the type and its nested types; hashing and
/// <c>RandomNumberGenerator</c> are not restricted; HKDF, ML-DSA and the certificate ML-DSA key getter
/// are; an entry naming no scanned type is reported as stale; and a map that declares modules is
/// scanned over its module layers only. The assembly holds other types too, so the assertions read
/// what the report names rather than whether it is empty.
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

    [Fact]
    public void KeyDerivationAndPostQuantumPrimitives_AreReportedWithTheirNames()
    {
        var report = Report([]);

        report.Should().Contain(
            $"{FixtureNamespace}.{nameof(PlantedHkdfFixture)} references System.Security.Cryptography.HKDF");
        report.Should().Contain(
            $"{FixtureNamespace}.{nameof(PlantedMlDsaFixture)} references System.Security.Cryptography.MLDsa");
        report.Should().Contain(
            $"{FixtureNamespace}.{nameof(PlantedMlDsaCertificateKeyFixture)} references X509Certificate2.GetMLDsaPrivateKey");
    }

    [Fact]
    public void EveryRestrictedPrimitive_NamesARealPlatformType()
    {
        var cryptographyAssembly = typeof(System.Security.Cryptography.RSA).Assembly;

        ArchitectureRules.RestrictedCryptographyPrimitives
            .Where(name => cryptographyAssembly.GetType(name, throwOnError: false) is null)
            .Should().BeEmpty("matching is ordinal on whole name segments, so a misspelled entry would match nothing");
    }

    [Fact]
    public void AllowlistEntryNamingNoType_IsReportedAsStale() =>
        Report([$"{FixtureNamespace}.RenamedKeyOwnerFixture"]).Should().Contain(
            $"allowlist entry {FixtureNamespace}.RenamedKeyOwnerFixture names no scanned type (stale: remove it)",
            "a dead entry would silently pre-approve a later type that reuses the name");

    [Fact]
    public void AllowlistEntryNamingAnOuterType_IsNotStale() =>
        Report([$"{FixtureNamespace}.{nameof(AllowlistedKeyOwnerFixture)}"]).Should().NotContain(
            $"allowlist entry {FixtureNamespace}.{nameof(AllowlistedKeyOwnerFixture)}",
            "the entry names a scanned type");

    [Fact]
    public void ModuleMap_SkipsTheFrameworkLayers()
    {
        var report = Report([], new ModuleAssemblyMap());

        report.Should().BeEmpty(
            "a map that declares modules is scanned over its module layers only (here a key-free one), so the planted framework-layer key uses are not the consumer's to list");
    }

    [Fact]
    public void ModuleMap_ReportsAFrameworkTypeEntryAsStale() =>
        Report([$"{FixtureNamespace}.{nameof(PlantedRsaSignerFixture)}"], new ModuleAssemblyMap()).Should().Contain(
            $"allowlist entry {FixtureNamespace}.{nameof(PlantedRsaSignerFixture)} names no scanned type",
            "a consumer restating a framework type would couple itself to framework internals");

    /// <summary>The base fact's failure message over the fixture map, or empty when it passes.</summary>
    private static string Report(IReadOnlyCollection<string> allowed, IArchitectureMap? map = null)
    {
        try
        {
            new PlantedCryptographyUsage(allowed, map ?? new FixtureAssemblyMap())
                .Cryptographic_primitives_are_referenced_only_by_allowlisted_types();
            return string.Empty;
        }
        catch (XunitException exception)
        {
            return exception.Message;
        }
    }

    /// <summary>The base under test, pointed at a caller-chosen map with a caller-chosen allowlist.</summary>
    private sealed class PlantedCryptographyUsage(IReadOnlyCollection<string> allowed, IArchitectureMap map)
        : CryptographyUsageTestsBase
    {
        protected override IArchitectureMap Map { get; } = map;

        protected override IReadOnlyCollection<string> AllowedCryptographyUsers { get; } = allowed;
    }

    /// <summary>
    /// A consumer-shaped map: this test assembly as a framework layer, and a key-free assembly as the
    /// one module layer, so only the module layer is scanned.
    /// </summary>
    private sealed class ModuleAssemblyMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Fixture";

        protected override IEnumerable<LayerRef> DefineLayers() =>
        [
            Framework(Layer.Domain, typeof(PlantedRsaSignerFixture).Assembly),
            Module("Fixtures", Layer.Shared, typeof(MMCA.Common.Shared.Abstractions.Result).Assembly),
        ];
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
