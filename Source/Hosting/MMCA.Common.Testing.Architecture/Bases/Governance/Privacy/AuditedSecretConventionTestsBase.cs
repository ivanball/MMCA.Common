namespace MMCA.Common.Testing.Architecture;

/// <summary>
/// Audit-trail secret fitness function: on every <c>IAuditedEntity</c> in the repo's Domain
/// assemblies, a property of any visibility whose name ends in <c>Hash</c>, <c>Secret</c>, <c>Token</c>,
/// <c>Salt</c> or <c>Password</c> must carry <c>[Sensitive]</c> or <c>[Pii]</c>, so the audit trail
/// records the redaction placeholder instead of the value of the secret (ADR-005).
/// </summary>
/// <remarks>
/// The name rule is a convention, not a proof: a secret named otherwise is not found, and a
/// non-secret with such a name needs <c>[Sensitive]</c> anyway to pass. A repo with no audited entity
/// passes vacuously unless it raises <see cref="MinimumAuditedEntities"/>.
/// </remarks>
public abstract class AuditedSecretConventionTestsBase
{
    protected abstract IArchitectureMap Map { get; }

    /// <summary>
    /// Minimum number of <c>IAuditedEntity</c> classes the scan must find in the map's Domain
    /// assemblies, so a map that drops a module's Domain assembly cannot let the rule pass without
    /// reading anything. Defaults to 0 (no floor); raise it to the repo's known count.
    /// </summary>
    protected virtual int MinimumAuditedEntities => 0;

    [Fact]
    public void AuditedEntities_AreDiscovered_GateIsNotVacuous() =>
        ArchitectureRules.AuditedEntityCount(Map).Should().BeGreaterThanOrEqualTo(
            MinimumAuditedEntities,
            because: "the audited-secret rule must actually read the repo's audited entities; finding fewer means the map omits a module Domain assembly and the rule passes without reading anything");

    [Fact]
    public void AuditedEntitySecrets_ShouldCarry_SensitiveOrPii() => ArchitectureRules.AuditedSecretsAreMarked(Map);
}
