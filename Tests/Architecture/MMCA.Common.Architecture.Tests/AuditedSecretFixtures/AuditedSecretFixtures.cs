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

/// <summary>An audited entity whose unmarked secret is internal: a mapped column all the same, so the rule must fail on it.</summary>
public sealed class AuditedWithUnmarkedInternalSecret : IAuditedEntity
{
    internal string ApiTokenHash { get; init; } = string.Empty;
}

/// <summary>A base class with an unmarked private secret.</summary>
public abstract class UnmarkedPrivateSecretBase
{
    private string RecoveryToken { get; init; } = string.Empty;

    public bool HasRecoveryToken() => RecoveryToken.Length > 0;
}

/// <summary>An audited entity inheriting an unmarked private secret: the rule must fail on it.</summary>
public sealed class AuditedWithInheritedPrivateSecret : UnmarkedPrivateSecretBase, IAuditedEntity;

/// <summary>An audited entity whose internal secret carries <c>[Sensitive]</c>: the rule must pass.</summary>
public sealed class AuditedWithSensitiveInternalSecret : IAuditedEntity
{
    [Sensitive]
    internal string ApiTokenHash { get; init; } = string.Empty;
}

/// <summary>A contract naming a secret.</summary>
public interface IHasApiToken
{
    string ApiToken { get; }
}

/// <summary>
/// An audited entity that implements a secret-named member explicitly, over a marked column. The explicit
/// member is a private property that is not a column of its own, so the rule must pass.
/// </summary>
public sealed class AuditedWithExplicitInterfaceSecret : IAuditedEntity, IHasApiToken
{
    [Sensitive]
    public string StoredApiToken { get; init; } = string.Empty;

    string IHasApiToken.ApiToken => StoredApiToken;
}

/// <summary>A type that is not audited: the rule does not apply, marker or not.</summary>
public sealed class NotAuditedWithUnmarkedSecret
{
    public string ApiTokenHash { get; init; } = string.Empty;
}
