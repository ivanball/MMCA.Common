using System.Security.Claims;

namespace MMCA.Common.API.Authentication;

/// <summary>
/// Who an external provider vouched for, read from the claims of its ticket: the identity a completed
/// sign-in hands to the account, and the one that waits on the server while the account asks for a
/// second-factor code (<see cref="WaitingExternalSignIns"/>). It never leaves the server.
/// </summary>
/// <param name="Provider">The provider name (the ticket's authentication type).</param>
/// <param name="ProviderKey">The provider's identifier of the user.</param>
/// <param name="Email">The address the provider sent.</param>
/// <param name="FirstName">The first name, or a placeholder.</param>
/// <param name="LastName">The last name, or a placeholder.</param>
/// <param name="EmailVerified">Whether the provider asserted the address as verified.</param>
internal sealed record ExternalIdentity(
    string Provider,
    string ProviderKey,
    string Email,
    string FirstName,
    string LastName,
    bool EmailVerified)
{
    // The GitHub handler maps ClaimTypes.Name to the login handle and the profile display name here.
    private const string GitHubDisplayNameClaimType = "urn:github:name";

    // Stand-ins for a name the provider did not supply. Never empty: user invariants reject an
    // empty first or last name, so an empty value fails the first external sign-up outright.
    private const string PlaceholderFirstName = "User";
    private const string PlaceholderLastName = "User";

    /// <summary>Reads the identity from a provider's claims.</summary>
    /// <param name="claims">The principal of the external ticket.</param>
    /// <returns>The identity, or <see langword="null"/> when the provider sent no identifier or no address.</returns>
    internal static ExternalIdentity? FromClaims(ClaimsPrincipal claims)
    {
        var providerKey = claims.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var email = claims.FindFirst(ClaimTypes.Email)?.Value;
        if (string.IsNullOrEmpty(providerKey) || string.IsNullOrEmpty(email))
        {
            return null;
        }

        var (firstName, lastName) = ExtractName(claims);

        // Fail closed: an absent or unparseable assertion reads as unverified.
        var emailVerified = bool.TryParse(claims.FindFirst(OidcClaimNormalizer.EmailVerifiedClaimType)?.Value, out var verified)
            && verified;
        return new ExternalIdentity(
            claims.Identity?.AuthenticationType ?? "Unknown", providerKey, email, firstName, lastName, emailVerified);
    }

    private static (string FirstName, string LastName) ExtractName(ClaimsPrincipal claims)
    {
        var givenName = claims.FindFirst(ClaimTypes.GivenName)?.Value;
        var surname = claims.FindFirst(ClaimTypes.Surname)?.Value;

        if (!string.IsNullOrWhiteSpace(givenName) && !string.IsNullOrWhiteSpace(surname))
        {
            return (givenName, surname);
        }

        // GitHub maps ClaimTypes.Name to the LOGIN handle and puts the profile display name in
        // "urn:github:name", so the display-name claim wins whenever the provider issues one.
        var fullName = claims.FindFirst(GitHubDisplayNameClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(fullName))
        {
            fullName = claims.FindFirst(ClaimTypes.Name)?.Value;
        }

        var (fallbackFirst, fallbackLast) = SplitFullName(fullName);
        var firstName = string.IsNullOrWhiteSpace(givenName) ? fallbackFirst : givenName;
        var lastName = string.IsNullOrWhiteSpace(surname) ? fallbackLast : surname;
        return (firstName, lastName);
    }

    /// <summary>
    /// Splits a display name at its first space. A missing or single-token name yields the
    /// placeholders, never an empty last name: user invariants reject an empty last name, which
    /// would bounce every such first sign-up back to the login page.
    /// </summary>
    private static (string First, string Last) SplitFullName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return (PlaceholderFirstName, PlaceholderLastName);
        }

        var trimmed = fullName.Trim();
        var spaceIndex = trimmed.IndexOf(' ', StringComparison.Ordinal);
        if (spaceIndex <= 0)
        {
            return (PlaceholderFirstName, PlaceholderLastName);
        }

        var last = trimmed[(spaceIndex + 1)..].Trim();
        return (trimmed[..spaceIndex], last.Length == 0 ? PlaceholderLastName : last);
    }
}
