using System.Security.Claims;

namespace MMCA.Common.Application.Interfaces.Infrastructure.Auth;

/// <summary>
/// Generates and validates JWT access and refresh tokens for authentication.
/// </summary>
public interface ITokenService
{
    /// <summary>Generates a signed JWT access token containing user claims.</summary>
    /// <param name="userId">The user's identifier.</param>
    /// <param name="email">The user's email address.</param>
    /// <param name="role">The user's role, as the host names it.</param>
    /// <param name="fullName">The user's full display name.</param>
    /// <param name="additionalClaims">Optional module-specific claims to include in the token.</param>
    /// <returns>The signed JWT token string.</returns>
    string GenerateAccessToken(
        UserIdentifierType userId,
        string email,
        string role,
        string fullName,
        IEnumerable<Claim>? additionalClaims = null);

    /// <summary>
    /// Generates a signed JWT access token that expires after <paramref name="lifetime"/> instead of
    /// the configured access-token lifetime. Used for the read-only view-as token (ADR-137), which
    /// must never outlive its 15-minute grant.
    /// </summary>
    /// <remarks>
    /// Every implementation must honor <paramref name="lifetime"/>: minting with the configured
    /// lifetime instead would hand out a view-as token that outlives its grant. On a host that holds
    /// the grant store (<c>ViewAs:HostsGrantStore</c>) the view-as guard checks the grant's own expiry
    /// on every request as well, so such a token is still refused there once its grant expires, but only
    /// as a second line. A service without the store checks the token's own expiry and the grant-ended
    /// marker, so it would keep accepting that token.
    /// </remarks>
    /// <param name="userId">The user's identifier.</param>
    /// <param name="email">The user's email address.</param>
    /// <param name="role">The user's role, as the host names it.</param>
    /// <param name="fullName">The user's full display name.</param>
    /// <param name="additionalClaims">Additional claims to include in the token.</param>
    /// <param name="lifetime">How long the token is valid for.</param>
    /// <returns>The signed JWT token string.</returns>
    string GenerateShortLivedAccessToken(
        UserIdentifierType userId,
        string email,
        string role,
        string fullName,
        IEnumerable<Claim>? additionalClaims,
        TimeSpan lifetime);

    /// <summary>Generates a cryptographically random refresh token.</summary>
    /// <returns>A base64-encoded refresh token string.</returns>
    string GenerateRefreshToken();

    /// <summary>
    /// Gets the lifetime of issued access tokens. An implementation derives it from the same settings
    /// it mints with, so the expiry reported to clients matches the token's actual <c>exp</c>.
    /// </summary>
    TimeSpan AccessTokenLifetime { get; }

    /// <summary>
    /// Gets the absolute lifetime of issued refresh tokens (BR-205), derived from the same settings
    /// the sessions are stamped with.
    /// </summary>
    TimeSpan RefreshTokenLifetime { get; }

    /// <summary>
    /// Extracts claims from an expired access token without validating its lifetime.
    /// Used during token refresh to identify the user.
    /// </summary>
    /// <param name="token">The expired JWT token string.</param>
    /// <returns>The claims principal, or <see langword="null"/> if the token is invalid.</returns>
    ClaimsPrincipal? GetPrincipalFromExpiredToken(string token);
}
