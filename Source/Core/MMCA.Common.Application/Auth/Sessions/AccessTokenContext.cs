using System.Globalization;
using System.Security.Claims;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Application.Auth.Sessions;

/// <summary>
/// What the framework knows about the access token being minted: the session it belongs to, how and
/// when the user signed in, and the name to show. The app adds its own claims and never has to repeat
/// these.
/// </summary>
/// <param name="SessionId">The refresh session the token is minted for (<c>sid</c>).</param>
/// <param name="DisplayName">The user's display name.</param>
/// <param name="MultiFactorMethod">The second-factor method that verified (<c>mfa</c>), or null for none.</param>
/// <param name="AuthenticatedAt">
/// The sign-in instant (<c>auth_time</c>), unchanged by a refresh, or null for a session whose tokens
/// never carried one.
/// </param>
public sealed record AccessTokenContext(
    Guid SessionId,
    [property: Pii] string DisplayName,
    string? MultiFactorMethod = null,
    DateTimeOffset? AuthenticatedAt = null)
{
    /// <summary>
    /// The <c>sid</c>, <c>mfa</c> and <c>auth_time</c> claims, each present only when it has a value.
    /// </summary>
    /// <returns>The claims every token minted for this session carries.</returns>
    public IReadOnlyList<Claim> ToClaims()
    {
        // "D" (lower-case, hyphenated) is the canonical Guid text form, and the one
        // ClaimsPrincipalExtensions.FindSessionId parses back.
        List<Claim> claims = [new Claim(AuthClaimTypes.SessionId, SessionId.ToString("D", CultureInfo.InvariantCulture))];

        if (MultiFactorMethod is { } method)
        {
            claims.Add(new Claim(AuthClaimTypes.MultiFactor, method));
        }

        if (AuthenticatedAt is { } signedInAt)
        {
            claims.Add(new Claim(
                AuthClaimTypes.AuthTime,
                signedInAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                ClaimValueTypes.Integer64));
        }

        return claims;
    }
}
