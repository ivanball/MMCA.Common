using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Interfaces;

namespace MMCA.Common.Architecture.Tests.AuditedSecretFixtures;

/// <summary>An audited entity whose secret carries no marker: the rule must fail on it.</summary>
public sealed class AuditedWithUnmarkedSecret : IAuditedEntity
{
    public string ApiTokenHash { get; init; } = string.Empty;
}

/// <summary>An audited entity whose secret carries <c>[Sensitive]</c>: the rule must pass.</summary>
public sealed class AuditedWithSensitiveSecret : IAuditedEntity
{
    [Sensitive]
    public string ApiTokenHash { get; init; } = string.Empty;
}

/// <summary>An audited entity whose secret carries <c>[Pii]</c>: the rule must pass.</summary>
public sealed class AuditedWithPiiSecret : IAuditedEntity
{
    [Pii]
    public string ApiTokenHash { get; init; } = string.Empty;
}

/// <summary>An audited entity whose unmarked secret is binary: the rule must still fail on it.</summary>
public sealed class AuditedWithUnmarkedBinarySecret : IAuditedEntity
{
    public byte[] PasswordSalt { get; init; } = [];
}

/// <summary>
/// An audited entity with a secret-named flag that only reports whether a secret exists: a
/// <see langword="bool"/> cannot carry a secret, so the rule must pass.
/// </summary>
public sealed class AuditedWithSecretNamedFlag : IAuditedEntity
{
    [Sensitive]
    public string PasswordHash { get; init; } = string.Empty;

    public bool HasLocalPassword => PasswordHash.Length > 0;
}

/// <summary>A type that is not audited: the rule does not apply, marker or not.</summary>
public sealed class NotAuditedWithUnmarkedSecret
{
    public string ApiTokenHash { get; init; } = string.Empty;
}
