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

/// <summary>A type that is not audited: the rule does not apply, marker or not.</summary>
public sealed class NotAuditedWithUnmarkedSecret
{
    public string ApiTokenHash { get; init; } = string.Empty;
}
