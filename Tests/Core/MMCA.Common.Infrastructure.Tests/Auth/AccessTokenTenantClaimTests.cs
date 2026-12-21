using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Infrastructure.Tests.Auth;

/// <summary>
/// Item 12, part 1: an access token minted while a tenant is resolved carries that tenant under the
/// configured claim type, so a connection that presents only the bearer (the live hub) can resolve
/// its tenant from the claim, which is the default and only default resolution strategy.
/// </summary>
/// <remarks>
/// Composed from the framework's own registration calls (<c>AddInfrastructure</c>,
/// <c>AddMultiTenancy</c>) and minted through what the sign-in path mints with:
/// <c>AuthenticationServiceBase.TokenService</c> is <see cref="IAuthSessionIssuer.TokenService"/>, the
/// scoped issuer's wrapper over the singleton <c>ITokenService</c>. A claim added by the wrapper or
/// by the token service underneath is seen alike. The JWT options binding and the permission
/// registry stand in for <c>AddCommonAuthentication</c>, which lives in the API layer this project
/// does not reference.
/// </remarks>
public sealed class AccessTokenTenantClaimTests
{
    private static ServiceProvider BuildProvider(string? claimType = null)
    {
        Dictionary<string, string?> values = new(StringComparer.Ordinal)
        {
            ["ConnectionStrings:SQLServerConnectionString"] = "Server=test;Database=test",
            ["Jwt:SigningAlgorithm"] = "HS256",
            ["Jwt:SecretForKey"] = "dGVzdGtleXRoYXRpc2xvbmdlbm91Z2hmb3JiYXNlNjR0ZXN0a2V5dGhhdGlzbG9uZw==",
            ["Jwt:Issuer"] = "https://test",
            ["Jwt:Audience"] = "test",
            ["Jwt:AccessTokenExpirationMinutes"] = "30",
            ["Jwt:RefreshTokenExpirationDays"] = "7",
            ["Tenancy:Enabled"] = "true",
        };
        if (claimType is not null)
        {
            values["Tenancy:ClaimType"] = claimType;
        }

        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration);
        services.AddMultiTenancy(configuration);
        services.AddOptions<JwtSettings>().Bind(configuration.GetSection(JwtSettings.SectionName));
        services.TryAddSingleton<IPermissionRegistry>(new PermissionRegistryBuilder().Build());
        services.TryAddSingleton(TimeProvider.System);

        return services.BuildServiceProvider();
    }

    /// <summary>Mints the way the sign-in path does, in a scope resolved to <paramref name="tenantId"/> (none when null).</summary>
    private static JwtSecurityToken MintInScope(ServiceProvider provider, string? tenantId, IEnumerable<Claim>? additionalClaims = null)
    {
        using var scope = provider.CreateScope();
        if (tenantId is not null)
        {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(tenantId);
        }

        var issuer = scope.ServiceProvider.GetRequiredService<IAuthSessionIssuer>();
        var token = issuer.TokenService.GenerateAccessToken(42, "user@test.com", "Manager", "Test User", additionalClaims);
        return new JwtSecurityTokenHandler().ReadJwtToken(token);
    }

    [Fact]
    public async Task AccessToken_MintedWhileATenantIsResolved_CarriesTheTenantClaim()
    {
        await using var provider = BuildProvider();

        var jwt = MintInScope(provider, "acme");

        jwt.Claims.Where(c => c.Type == "tenant_id").Select(c => c.Value).Should().Equal(
            ["acme"],
            "a bearer-only connection resolves its tenant from this claim");
    }

    [Fact]
    public async Task AccessToken_CarriesTheTenantUnderTheConfiguredClaimType()
    {
        await using var provider = BuildProvider(claimType: "org");

        var jwt = MintInScope(provider, "acme");

        jwt.Claims.Where(c => c.Type == "org").Select(c => c.Value).Should().Equal("acme");
    }

    // PIN (green today): with no tenant resolved the token carries no tenant claim.
    [Fact]
    public async Task AccessToken_MintedWithNoTenantResolved_CarriesNoTenantClaim()
    {
        await using var provider = BuildProvider();

        var jwt = MintInScope(provider, tenantId: null);

        jwt.Claims.Should().NotContain(c => c.Type == "tenant_id");
    }

    // PIN (green today): a caller that supplied the claim keeps it, and it is the only one.
    [Fact]
    public async Task AccessToken_WhenTheCallerSuppliedTheClaim_CarriesExactlyTheCallersOne()
    {
        await using var provider = BuildProvider();

        var jwt = MintInScope(provider, "acme", [new Claim("tenant_id", "callers-tenant")]);

        jwt.Claims.Where(c => c.Type == "tenant_id").Select(c => c.Value).Should().Equal("callers-tenant");
    }
}
