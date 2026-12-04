using System.Net;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.API.RateLimiting;
using MMCA.Common.API.Startup;
using MMCA.Common.API.Startup.Endpoints;
using MMCA.Common.Infrastructure.Auth;

namespace MMCA.Common.API.Tests.Startup.Endpoints;

/// <summary>
/// The JWKS (<c>/.well-known/jwks.json</c>) and OpenID discovery (<c>/.well-known/openid-configuration</c>)
/// documents through a real host that registers <c>AddCommonRateLimiting</c> and runs
/// <c>UseRateLimiter</c>: both answer with <c>Cache-Control: public, max-age=300</c>, an identical body on
/// every request, and the per-IP <c>wellknown</c> policy (60 per minute by default, configurable under
/// <c>RateLimiting:WellKnownPermitLimit</c>) answers the 61st request from one address with 429 while
/// another address is still served. The client address is stamped from a test header ahead of the
/// limiter, standing in for the forwarded-headers step of the real pipeline.
/// </summary>
public sealed class WellKnownEndpointHardeningTests
{
    private const string ClientIpHeader = "X-Test-Client-IP";
    private const string Issuer = "https://gateway.example.com:6001";

    public static TheoryData<string> DiscoveryPaths =>
    [
        JwksEndpointExtensions.DefaultJwksPath,
        OidcDiscoveryEndpointExtensions.DefaultOidcDiscoveryPath,
    ];

    // ── Cache-Control ──
    [Theory]
    [MemberData(nameof(DiscoveryPaths))]
    public async Task Get_ServesThePublicFiveMinuteCacheControlHeader(string path)
    {
        using var rsa = RSA.Create(2048);
        await using WebApplication app = await CreateHostAsync(CreateProvider(rsa));
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await SendAsync(client, path, "203.0.113.10");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl.Should().NotBeNull("the discovery documents must be cacheable by an ingress or a validator");
        response.Headers.CacheControl!.Public.Should().BeTrue();
        response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromSeconds(300));
        response.Headers.GetValues("Cache-Control").Should().ContainSingle()
            .Which.Replace(" ", string.Empty, StringComparison.Ordinal)
            .Should().Be("public,max-age=300");
    }

    // ── Per-IP wellknown policy, default 60 per minute ──
    [Theory]
    [MemberData(nameof(DiscoveryPaths))]
    public async Task Get_The61stRequestFromOneIpInsideAMinute_Is429_AndTheBodyNeverChanges(string path)
    {
        using var rsa = RSA.Create(2048);
        await using WebApplication app = await CreateHostAsync(CreateProvider(rsa));
        using HttpClient client = app.GetTestClient();

        string? firstBody = null;
        for (int i = 1; i <= 60; i++)
        {
            using HttpResponseMessage allowed = await SendAsync(client, path, "203.0.113.20");
            allowed.StatusCode.Should().Be(HttpStatusCode.OK, "request {0} of 60 is inside the default window", i);

            string body = await allowed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            firstBody ??= body;
            body.Should().Be(firstBody, "request {0} must serve the same document as the first", i);
        }

        using HttpResponseMessage refused = await SendAsync(client, path, "203.0.113.20");
        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the 61st request from one IP inside a minute exceeds the wellknown policy");

        using HttpResponseMessage otherIp = await SendAsync(client, path, "203.0.113.21");
        otherIp.StatusCode.Should().Be(HttpStatusCode.OK, "the window is per client IP");
        (await otherIp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be(firstBody);
    }

    [Theory]
    [MemberData(nameof(DiscoveryPaths))]
    public async Task Get_WithAConfiguredWellKnownPermitLimit_RefusesTheRequestPastThatLimit(string path)
    {
        using var rsa = RSA.Create(2048);
        await using WebApplication app = await CreateHostAsync(
            CreateProvider(rsa),
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [$"{RateLimitingSettings.SectionName}:{nameof(RateLimitingSettings.WellKnownPermitLimit)}"] = "3",
            });
        using HttpClient client = app.GetTestClient();

        for (int i = 1; i <= 3; i++)
        {
            using HttpResponseMessage allowed = await SendAsync(client, path, "198.51.100.7");
            allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using HttpResponseMessage refused = await SendAsync(client, path, "198.51.100.7");
        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "RateLimiting:WellKnownPermitLimit=3 allows three requests per minute");
    }

    [Fact]
    public void WellKnownPermitLimit_DefaultsTo60()
        => new RateLimitingSettings().WellKnownPermitLimit.Should().Be(60);

    // ── The serialized key set follows the provider's keys ──
    [Fact]
    public async Task GetJwks_AfterTheProviderSwapsItsKeySet_ServesTheNewKeys()
    {
        var provider = new SwappableJwksProvider { Current = KeySet("key-a") };
        await using WebApplication app = await CreateHostAsync(provider);
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage first = await SendAsync(client, JwksEndpointExtensions.DefaultJwksPath, "192.0.2.1");
        string firstBody = await first.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        provider.Current = KeySet("key-b");
        using HttpResponseMessage second = await SendAsync(client, JwksEndpointExtensions.DefaultJwksPath, "192.0.2.1");
        string secondBody = await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        firstBody.Should().Contain("key-a").And.NotContain("key-b");
        secondBody.Should().Contain("key-b").And.NotContain("key-a", "a changed key set must be served, not the cached document of the previous one");
    }

    // ── Helpers ──
    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string clientIp)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Add(ClientIpHeader, clientIp);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static RsaJwksProvider CreateProvider(RSA rsa) =>
        new(Options.Create(new JwksSettings
        {
            Enabled = true,
            KeyId = "wellknown-test-key",
            RsaPublicKeyPem = rsa.ExportSubjectPublicKeyInfoPem(),
        }));

    private static JsonWebKeySet KeySet(string keyId)
    {
        var keySet = new JsonWebKeySet();
        keySet.Keys.Add(new JsonWebKey { Kid = keyId, Kty = "RSA", Use = "sig", Alg = "RS256", N = "AQAB", E = "AQAB" });
        return keySet;
    }

    private static async Task<WebApplication> CreateHostAsync(
        IJwksProvider provider,
        Dictionary<string, string?>? settings = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Jwt:Issuer"] = Issuer };
        foreach ((string key, string? value) in settings ?? [])
        {
            values[key] = value;
        }

        builder.Configuration.AddInMemoryCollection(values);
        builder.Services.AddSingleton(provider);
        builder.Services.AddCommonRateLimiting(builder.Configuration);

        WebApplication app = builder.Build();
        app.Use((context, next) =>
        {
            if (context.Request.Headers.TryGetValue(ClientIpHeader, out var ip))
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(ip.ToString());
            }

            return next(context);
        });
        app.UseRouting();
        app.UseRateLimiter();
        app.MapJwksEndpoint();
        app.MapOidcDiscoveryEndpoint();
        await app.StartAsync(TestContext.Current.CancellationToken);

        return app;
    }

    private sealed class SwappableJwksProvider : IJwksProvider
    {
        public JsonWebKeySet Current { get; set; } = new();

        public JsonWebKeySet GetJsonWebKeySet() => Current;
    }
}
