using MMCA.Common.Architecture.Tests.AuditedSecretFixtures;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Governance.Privacy;

/// <summary>
/// The audited-secret rule over the framework's own Domain assembly (inherited fact), plus a
/// self-test of the rule over the fixtures beside <see cref="AuditedWithUnmarkedSecret"/>: an unmarked
/// secret on an audited entity fails and is named, while <c>[Sensitive]</c>, <c>[Pii]</c> and a type
/// that is not audited each pass. The framework's Domain declares no <c>IAuditedEntity</c>, so the
/// inherited non-vacuity floor stays at its default of 0 here; consumers raise it to their count.
/// </summary>
public sealed class AuditedSecretConventionTests : AuditedSecretConventionTestsBase
{
    protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();

    [Fact]
    public void UnmarkedSecretOnAnAuditedEntity_Fails()
    {
        var act = () => ArchitectureRules.AuditedSecretsAreMarked([typeof(AuditedWithUnmarkedSecret)]);

        act.Should().Throw<XunitException>()
            .Which.Message.Should().Contain($"{nameof(AuditedWithUnmarkedSecret)}.{nameof(AuditedWithUnmarkedSecret.ApiTokenHash)}");
    }

    [Fact]
    public void UnmarkedBinarySecretOnAnAuditedEntity_Fails()
    {
        var act = () => ArchitectureRules.AuditedSecretsAreMarked([typeof(AuditedWithUnmarkedBinarySecret)]);

        act.Should().Throw<XunitException>()
            .Which.Message.Should().Contain($"{nameof(AuditedWithUnmarkedBinarySecret)}.{nameof(AuditedWithUnmarkedBinarySecret.PasswordSalt)}");
    }

    [Theory]
    [InlineData(typeof(AuditedWithUnmarkedInternalSecret), nameof(AuditedWithUnmarkedInternalSecret.ApiTokenHash))]
    [InlineData(typeof(AuditedWithInheritedPrivateSecret), "RecoveryToken")]
    public void UnmarkedNonPublicSecretOnAnAuditedEntity_Fails(Type type, string property)
    {
        ArgumentNullException.ThrowIfNull(type);

        var act = () => ArchitectureRules.AuditedSecretsAreMarked([type]);

        act.Should().Throw<XunitException>()
            .Which.Message.Should().Contain($"{type.Name}.{property}");
    }

    [Theory]
    [InlineData(typeof(AuditedWithSensitiveInternalSecret))]
    [InlineData(typeof(AuditedWithExplicitInterfaceSecret))]
    [InlineData(typeof(AuditedWithSensitiveSecret))]
    [InlineData(typeof(AuditedWithPiiSecret))]
    [InlineData(typeof(NotAuditedWithUnmarkedSecret))]
    [InlineData(typeof(AuditedWithSecretNamedFlag))]
    public void MarkedSecretOrUnauditedType_Passes(Type type) =>
        FluentActions.Invoking(() => ArchitectureRules.AuditedSecretsAreMarked([type]))
            .Should().NotThrow();

    [Fact]
    public void FloorAboveTheDiscoveredCount_FailsTheNonVacuityGuard()
    {
        var act = () => new OverFlooredAuditedSecretTests().AuditedEntities_AreDiscovered_GateIsNotVacuous();

        act.Should().Throw<XunitException>().Which.Message.Should().Contain("audited entities");
    }

    private sealed class OverFlooredAuditedSecretTests : AuditedSecretConventionTestsBase
    {
        protected override IArchitectureMap Map { get; } = new CommonArchitectureMap();

        protected override int MinimumAuditedEntities => int.MaxValue;
    }
}
