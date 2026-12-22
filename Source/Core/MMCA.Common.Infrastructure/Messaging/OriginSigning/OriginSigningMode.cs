namespace MMCA.Common.Infrastructure.Messaging.OriginSigning;

/// <summary>
/// How a host treats the origin (user, roles, permissions, tenant, correlation id) a background hop
/// restores: a broker message, an outbox row, an internal-command row (STRIDE-S-001/T-001).
/// </summary>
public enum OriginSigningMode
{
    /// <summary>Neither signs nor verifies: every origin is restored as it arrives.</summary>
    Off = 0,

    /// <summary>
    /// Signs when a key is configured, and verifies, but restores an unsigned or failed origin anyway
    /// with a Warning and a <c>mmca.origin.verifications</c> count. The default, and the posture for
    /// a rollout's grace window.
    /// </summary>
    Permissive = 1,

    /// <summary>
    /// Signs and verifies, and treats an unsigned or failed origin as no user: a broker message is
    /// dead-lettered, an outbox or internal-command row runs with no user and none of the row's
    /// tenant and logs an Error. Until <see cref="OriginSigningSettings.EnforceAfterUtc"/> it behaves as
    /// <see cref="Permissive"/>.
    /// </summary>
    Enforce = 2,
}
