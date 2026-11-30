namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Audit-trail secret fitness function: on every <c>IAuditedEntity</c> in the repo's Domain
/// assemblies, a public property whose name ends in <c>Hash</c>, <c>Secret</c>, <c>Token</c>,
/// <c>Salt</c> or <c>Password</c> must carry <c>[Sensitive]</c> or <c>[Pii]</c>, so the audit trail
/// records the redaction placeholder instead of the value of the secret (ADR-005).
/// </summary>
/// <remarks>
/// The name rule is a convention, not a proof: a secret named otherwise is not found, and a
/// non-secret with such a name needs <c>[Sensitive]</c> anyway to pass. A repo with no audited entity
/// passes vacuously.
/// </remarks>
public abstract class AuditedSecretConventionTestsBase
{
    protected abstract IArchitectureMap Map { get; }

    [Fact]
    public void AuditedEntitySecrets_ShouldCarry_SensitiveOrPii() => ArchitectureRules.AuditedSecretsAreMarked(Map);
}
