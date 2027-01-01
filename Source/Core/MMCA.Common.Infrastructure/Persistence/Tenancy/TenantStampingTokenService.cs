using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Infrastructure.Persistence.Tenancy;

/// <summary>
/// Pass-through <see cref="ITokenService"/> that adds the tenant claim to every access token minted
/// while a tenant is resolved in the scope, under <see cref="TenancySettings.ClaimType"/>. It is what
/// <see cref="AuthSessionIssuer"/> mints through, so every token of the sign-in path (sign-in,
/// refresh, two-factor completion) names the tenant it was issued in. Machine-client and view-as tokens
/// are minted through it too.
/// </summary>
/// <remarks>
/// <para>
/// Without the claim a token cannot be resolved back to its tenant by the default resolution order
/// (the claim alone), and a live connection, which carries only its bearer, has no tenant at all.
/// </para>
/// <para>
/// A token of an account in the tenant's own database also carries
/// <see cref="AuthClaimTypes.AccountTenant"/>, which is how every service, including one that does not
/// know where the accounts are, reads that account's deleted-or-locked marker and not the one of another
/// person with the same id.
/// </para>
/// <para>
/// No tenant claim is added when tenancy is off, when no tenant is resolved (a system or all-tenants scope),
/// or when the caller already supplied a claim of that type: the caller's value stands. Scoped,
/// because the tenant is; the token service underneath stays the singleton that owns the keys.
/// A token an app mints from that singleton directly is not stamped: its caller supplies both claims.
/// </para>
/// </remarks>
internal sealed class TenantStampingTokenService(
    ITokenService inner,
    ITenantContext? tenantContext,
    IOptions<TenancySettings>? tenancy,
    IAccountDatabaseTenant? accountTenant) : ITokenService
{
    /// <inheritdoc />
    public TimeSpan AccessTokenLifetime => inner.AccessTokenLifetime;

    /// <inheritdoc />
    public TimeSpan RefreshTokenLifetime => inner.RefreshTokenLifetime;

    /// <summary>
    /// Builds the session issuer over a tenant-stamping token service. The registration factory for
    /// <see cref="IAuthSessionIssuer"/>: every other constructor argument comes from the container.
    /// </summary>
    /// <param name="serviceProvider">The scope's service provider.</param>
    /// <returns>The session issuer.</returns>
    internal static IAuthSessionIssuer CreateIssuer(IServiceProvider serviceProvider) =>
        Create<AuthSessionIssuer>(serviceProvider);

    /// <summary>Builds a service that mints tokens, giving it the tenant-stamping token service.</summary>
    /// <typeparam name="T">The service, which takes an <see cref="ITokenService"/>.</typeparam>
    /// <param name="serviceProvider">The scope's service provider.</param>
    /// <returns>The service.</returns>
    internal static T Create<T>(IServiceProvider serviceProvider) =>
        ActivatorUtilities.CreateInstance<T>(
            serviceProvider,
            new TenantStampingTokenService(
                serviceProvider.GetRequiredService<ITokenService>(),
                serviceProvider.GetService<ITenantContext>(),
                serviceProvider.GetService<IOptions<TenancySettings>>(),
                serviceProvider.GetService<IAccountDatabaseTenant>()));

    /// <inheritdoc />
    public string GenerateAccessToken(
        UserIdentifierType userId,
        string email,
        string role,
        string fullName,
        IEnumerable<Claim>? additionalClaims = null) =>
        inner.GenerateAccessToken(userId, email, role, fullName, Stamp(additionalClaims));

    /// <inheritdoc />
    public string GenerateShortLivedAccessToken(
        UserIdentifierType userId,
        string email,
        string role,
        string fullName,
        IEnumerable<Claim>? additionalClaims,
        TimeSpan lifetime) =>
        inner.GenerateShortLivedAccessToken(userId, email, role, fullName, Stamp(additionalClaims), lifetime);

    /// <inheritdoc />
    public string GenerateRefreshToken() => inner.GenerateRefreshToken();

    /// <inheritdoc />
    public ClaimsPrincipal? GetPrincipalFromExpiredToken(string token) =>
        inner.GetPrincipalFromExpiredToken(token);

    private IEnumerable<Claim>? Stamp(IEnumerable<Claim>? additionalClaims)
    {
        var claims = StampTenant(additionalClaims);
        return accountTenant?.TenantId is { } owner
            ? [.. (claims ?? []).Where(claim => claim.Type != AuthClaimTypes.AccountTenant), new Claim(AuthClaimTypes.AccountTenant, owner)]
            : claims;
    }

    private IEnumerable<Claim>? StampTenant(IEnumerable<Claim>? additionalClaims)
    {
        if (tenancy?.Value is not { Enabled: true } settings
            || tenantContext is not { IsResolved: true, TenantId: { } tenantId })
        {
            return additionalClaims;
        }

        List<Claim> claims = additionalClaims is null ? [] : [.. additionalClaims];
        if (claims.Exists(claim => string.Equals(claim.Type, settings.ClaimType, StringComparison.Ordinal)))
        {
            return claims;
        }

        claims.Add(new Claim(settings.ClaimType, tenantId));
        return claims;
    }
}
