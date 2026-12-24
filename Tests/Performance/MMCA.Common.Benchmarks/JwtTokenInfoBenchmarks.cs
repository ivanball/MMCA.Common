using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using BenchmarkDotNet.Attributes;
using MMCA.Common.UI.Services.Auth.Tokens;

namespace MMCA.Common.Benchmarks;

/// <summary>
/// The per-request bearer freshness check (UI-203): <see cref="JwtTokenInfo.IsFresh"/> runs on every
/// outgoing API call, on Blazor Server on the server's CPU. The baseline is the earlier shape, a new
/// <see cref="JwtSecurityTokenHandler"/> per call that parses the token twice; the production path reads
/// only the <c>exp</c> claim from the payload segment.
/// </summary>
[MemoryDiagnoser]
public class JwtTokenInfoBenchmarks
{
    private static readonly TimeSpan Skew = JwtTokenInfo.DefaultExpirySkew;

    private readonly string _token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        issuer: "https://identity.example",
        audience: "api",
        claims:
        [
            new Claim("sub", "6f1c2a0e-1d2b-4c3d-9e8f-0a1b2c3d4e5f"),
            new Claim("email", "someone@example.com"),
            new Claim("role", "Attendee"),
            new Claim("role", "Speaker"),
            new Claim("jti", "0b7c4a7e9c2d4f0e8a1b2c3d4e5f6a7b"),
        ],
        notBefore: DateTime.UtcNow.AddMinutes(-1),
        expires: DateTime.UtcNow.AddHours(1)));

    /// <summary>The earlier implementation: a handler per call, CanReadToken then ReadJwtToken.</summary>
    [Benchmark(Baseline = true)]
    public bool IsFresh_HandlerPerCall()
    {
        var handler = new JwtSecurityTokenHandler();
        return handler.CanReadToken(_token) && handler.ReadJwtToken(_token).ValidTo > DateTime.UtcNow + Skew;
    }

    /// <summary>Production path: the exp claim read straight from the payload.</summary>
    [Benchmark]
    public bool IsFresh_ExpClaimOnly() => JwtTokenInfo.IsFresh(_token, Skew, TimeProvider.System);
}
