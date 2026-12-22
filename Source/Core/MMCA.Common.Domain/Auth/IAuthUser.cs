namespace MMCA.Common.Domain.Auth;

/// <summary>
/// The credential surface an Identity module's <c>User</c> aggregate exposes to the shared
/// <c>AuthenticationServiceBase&lt;TUser&gt;</c> workflow (ADR-032 password material). Deliberately
/// minimal: profile fields, roles, linked aggregates and claim sources stay app-specific. The shared
/// workflow reaches them only through its per-app hooks (<c>CreateAccessToken</c>, <c>CreateUser</c>,
/// ...), never through this contract.
/// <para>
/// Refresh tokens are deliberately absent. They are rows in <see cref="RefreshSession"/>, one per
/// signed-in device, hashed at rest and reached through <c>IRefreshSessionStore</c>, so no usable
/// credential sits in the users table and the only credential this contract covers is the password.
/// </para>
/// </summary>
public interface IAuthUser
{
#pragma warning disable CA1819 // Properties should not return arrays — mirrors IPasswordHasher's byte[] material and the existing app User aggregates (EF-mapped varbinary columns).
    /// <summary>The PBKDF2 password hash, versioned or in the header-less legacy shape (ADR-032).</summary>
    byte[] PasswordHash { get; }

    /// <summary>The salt paired with <see cref="PasswordHash"/> (ADR-032).</summary>
    byte[] PasswordSalt { get; }
#pragma warning restore CA1819

    /// <summary>
    /// Gets a value indicating whether this account is the service account behind a machine client
    /// (ADR-140) rather than a person. A service account obtains tokens only through the client
    /// credentials grant: password sign-in, sign-in links, external login and passkeys refuse it, and
    /// it can never be viewed as. Defaults to <see langword="false"/>, so an app that has not adopted
    /// machine clients implements nothing.
    /// </summary>
    bool IsServiceAccount => false;
}
