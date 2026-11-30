using MMCA.Common.Architecture.Tests.AuditedSecretFixtures;
using MMCA.Common.Testing.Architecture;
using Xunit.Sdk;

namespace MMCA.Common.Architecture.Tests.Governance.Privacy;

/// <summary>
/// The audited-secret rule over the framework's own Domain assembly (inherited fact), plus a
/// self-test of the rule over the fixtures beside <see cref="AuditedWithUnmarkedSecret"/>: an unmarked
/// secret on an audited entity fails and is named, while <c>[Sensitive]</c>, <c>[Pii]</c> and a type
/// that is not audited each pass.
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
    [InlineData(typeof(AuditedWithSensitiveSecret))]
    [InlineData(typeof(AuditedWithPiiSecret))]
    [InlineData(typeof(NotAuditedWithUnmarkedSecret))]
    [InlineData(typeof(AuditedWithSecretNamedFlag))]
    public void MarkedSecretOrUnauditedType_Passes(Type type) =>
        FluentActions.Invoking(() => ArchitectureRules.AuditedSecretsAreMarked([type]))
            .Should().NotThrow();
}
