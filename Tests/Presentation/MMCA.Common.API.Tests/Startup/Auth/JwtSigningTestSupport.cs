using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.API.Startup;
using MMCA.Common.API.Startup.Endpoints;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.API.Tests.Startup.Auth;

/// <summary>
/// One generated key pair, held as PEM text the way a host's configuration carries it.
/// </summary>
/// <param name="PrivateKeyPem">The PKCS#8 private key.</param>
/// <param name="PublicKeyPem">The SubjectPublicKeyInfo public key.</param>
internal sealed record TestKeyPair(string PrivateKeyPem, string PublicKeyPem);

/// <summary>
/// Shared fixtures for the signing-algorithm, key-strength and clock-skew tests: key pairs generated
/// at test time (never committed), tokens minted by the framework's real issuer
/// (<see cref="TokenService"/>), an in-process validator host built with
/// <c>AddCommonAuthentication</c>, and a forwarded validator host built with
/// <c>AddForwardedJwtBearer</c> that discovers its keys from an in-memory Identity host serving the
/// real <c>/.well-known/openid-configuration</c> and <c>/.well-known/jwks.json</c> endpoints.
/// </summary>
internal static class JwtSigningTestSupport
{
    internal const string Issuer = "https://identity.test";
    internal const string Audience = "mmca-api";
    internal const string ProbePath = "/probe";

    private static readonly ConcurrentBag<TokenService> LiveIssuers = [];

    private static readonly Lazy<TestKeyPair> LazyRsa3072A = new(() => CreateRsa(3072));
    private static readonly Lazy<TestKeyPair> LazyRsa3072B = new(() => CreateRsa(3072));
    private static readonly Lazy<TestKeyPair> LazyRsa2048 = new(() => CreateRsa(2048));
    private static readonly Lazy<TestKeyPair> LazyEcP384 = new(() => CreateEc(ECCurve.NamedCurves.nistP384));
    private static readonly Lazy<TestKeyPair> LazyEcP256 = new(() => CreateEc(ECCurve.NamedCurves.nistP256));

    internal static TestKeyPair Rsa3072A => LazyRsa3072A.Value;

    internal static TestKeyPair Rsa3072B => LazyRsa3072B.Value;

    internal static TestKeyPair Rsa2048 => LazyRsa2048.Value;

    internal static TestKeyPair EcP384 => LazyEcP384.Value;

    internal static TestKeyPair EcP256 => LazyEcP256.Value;

    internal static string HmacSecret { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

    /// <summary>The key pair a given algorithm signs with in these tests (RSA-3072 A, or P-384).</summary>
    internal static TestKeyPair DefaultKeyFor(JwtSigningAlgorithm algorithm) =>
        algorithm == JwtSigningAlgorithm.ES384 ? EcP384 : Rsa3072A;

    /// <summary>JOSE <c>alg</c> header value for an algorithm, spelled out independently of the implementation.</summary>
    internal static string JoseName(JwtSigningAlgorithm algorithm) => algorithm switch
    {
        JwtSigningAlgorithm.RS256 => "RS256",
        JwtSigningAlgorithm.PS256 => "PS256",
        JwtSigningAlgorithm.ES384 => "ES384",
        JwtSigningAlgorithm.HS256 => "HS256",
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
    };

    /// <summary>Issuer-side <see cref="JwtSettings"/> for an algorithm and key pair.</summary>
    internal static JwtSettings IssuerSettings(JwtSigningAlgorithm algorithm, TestKeyPair? key = null)
    {
        key ??= algorithm == JwtSigningAlgorithm.HS256 ? null : DefaultKeyFor(algorithm);
        return algorithm switch
        {
            JwtSigningAlgorithm.HS256 => new JwtSettings
            {
                SigningAlgorithm = algorithm,
                SecretForKey = HmacSecret,
                Issuer = Issuer,
                Audience = Audience,
            },
            JwtSigningAlgorithm.ES384 => new JwtSettings
            {
                SigningAlgorithm = algorithm,
                EcPrivateKeyPem = key!.PrivateKeyPem,
                EcPublicKeyPem = key.PublicKeyPem,
                Issuer = Issuer,
                Audience = Audience,
            },
            JwtSigningAlgorithm.RS256 or JwtSigningAlgorithm.PS256 => new JwtSettings
            {
                SigningAlgorithm = algorithm,
                RsaPrivateKeyPem = key!.PrivateKeyPem,
                RsaPublicKeyPem = key.PublicKeyPem,
                Issuer = Issuer,
                Audience = Audience,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
        };
    }

    /// <summary>
    /// Mints an access token with the framework's real issuer. <paramref name="expiredBy"/> back-dates
    /// the issuer's clock so the token's <c>exp</c> lies that far in the past.
    /// </summary>
    internal static string MintToken(
        JwtSigningAlgorithm algorithm,
        TestKeyPair? key = null,
        string keyId = "current",
        TimeSpan? expiredBy = null,
        IReadOnlyList<JwksAdditionalKey>? additionalKeys = null)
    {
        var lifetime = TimeSpan.FromMinutes(5);
        var now = DateTimeOffset.UtcNow;
        var issuedAt = expiredBy is { } past ? now - lifetime - past : now;

        var tokenService = new TokenService(
            Options.Create(IssuerSettings(algorithm, key)),
            new PermissionRegistryBuilder().Build(),
            new FakeTimeProvider(issuedAt),
            NullLogger<TokenService>.Instance,
            Options.Create(new JwksSettings { KeyId = keyId, AdditionalKeys = additionalKeys ?? [] }));

        // Kept alive for the test process, as the singleton a host registers is: the IdentityModel
        // signature-provider cache is keyed by key material, so disposing one issuer would leave a
        // later issuer over the same key signing through the disposed key instance.
        LiveIssuers.Add(tokenService);

        return tokenService.GenerateShortLivedAccessToken(
            42, "user@example.test", "Member", "Test User", additionalClaims: null, lifetime);
    }

    /// <summary>
    /// An HS256 token signed with <paramref name="secretBytes"/> as the HMAC key: with an RSA public
    /// key's PEM as the secret this is the classic algorithm-confusion forgery.
    /// </summary>
    internal static string MintHs256Token(byte[] secretBytes, string keyId = "current")
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(secretBytes) { KeyId = keyId }, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims: [new Claim(JwtRegisteredClaimNames.Sub, "42")],
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    internal static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    /// <summary>The <c>alg</c> header of a compact JWT.</summary>
    internal static string HeaderAlg(string token) => new JwtSecurityTokenHandler().ReadJwtToken(token).Header.Alg;

    /// <summary>Configuration values for an in-process validator (<c>AddCommonAuthentication</c>).</summary>
    internal static Dictionary<string, string?> LocalValidatorConfig(
        JwtSigningAlgorithm algorithm,
        TestKeyPair? key = null)
    {
        var settings = IssuerSettings(algorithm, key);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Jwt:Issuer"] = Issuer,
            ["Jwt:Audience"] = Audience,
            ["Jwt:SigningAlgorithm"] = algorithm.ToString(),
        };

        if (algorithm == JwtSigningAlgorithm.HS256)
        {
            values["Jwt:SecretForKey"] = settings.SecretForKey;
        }
        else if (algorithm == JwtSigningAlgorithm.ES384)
        {
            values["Jwt:EcPrivateKeyPem"] = settings.EcPrivateKeyPem;
            values["Jwt:EcPublicKeyPem"] = settings.EcPublicKeyPem;
        }
        else
        {
            values["Jwt:RsaPrivateKeyPem"] = settings.RsaPrivateKeyPem;
            values["Jwt:RsaPublicKeyPem"] = settings.RsaPublicKeyPem;
        }

        return values;
    }

    /// <summary>
    /// Starts an in-memory host whose bearer validator is <c>AddCommonAuthentication</c>, exactly as a
    /// service host registers it, plus the <c>Jwks</c> options binding <c>AddInfrastructure</c>
    /// performs (bind, data annotations, validate on start) when <paramref name="bindJwksOptions"/> is set.
    /// </summary>
    internal static Task<IHost> StartLocalValidatorAsync(
        Dictionary<string, string?> configurationValues,
        string environmentName = "Production",
        ILoggerProvider? loggerProvider = null,
        bool bindJwksOptions = false) =>
        new HostBuilder()
            .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(configurationValues))
            .ConfigureLogging(logging =>
            {
                if (loggerProvider is not null)
                {
                    logging.AddProvider(loggerProvider);
                }
            })
            .ConfigureWebHost(webBuilder => webBuilder
                .UseTestServer()
                .UseEnvironment(environmentName)
                .ConfigureServices((context, services) =>
                {
                    services.AddRouting();
                    services.AddCommonAuthentication(context.Configuration);
                    if (bindJwksOptions)
                    {
                        services.AddOptions<JwksSettings>()
                            .Bind(context.Configuration.GetSection(JwksSettings.SectionName))
                            .ValidateDataAnnotations()
                            .ValidateOnStart();
                    }
                })
                .Configure(MapProbe))
            .StartAsync();

    /// <summary>
    /// Starts an in-memory Identity host serving the real discovery document and JWKS endpoint, its
    /// key set published by <see cref="RsaJwksProvider"/> from the given settings.
    /// </summary>
    internal static Task<IHost> StartIdentityHostAsync(JwtSettings jwtSettings, JwksSettings jwksSettings) =>
        new HostBuilder()
            .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Jwt:Issuer"] = Issuer }))
            .ConfigureWebHost(webBuilder => webBuilder
                .UseTestServer()
                .UseEnvironment(Environments.Production)
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddSingleton<IJwksProvider>(
                        new RsaJwksProvider(Options.Create(jwksSettings), Options.Create(jwtSettings)));
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapOidcDiscoveryEndpoint();
                        endpoints.MapJwksEndpoint();
                    });
                }))
            .StartAsync();

    /// <summary>
    /// Starts an in-memory service host whose bearer validator is <c>AddForwardedJwtBearer</c> against
    /// <see cref="Issuer"/>, in Production, with its metadata back-channel routed to the in-memory
    /// Identity host so discovery and JWKS retrieval run for real.
    /// </summary>
    internal static Task<IHost> StartForwardedValidatorAsync(IHost identityHost)
    {
        var backchannel = identityHost.GetTestServer().CreateHandler();
        return new HostBuilder()
            .ConfigureWebHost(webBuilder => webBuilder
                .UseTestServer()
                .UseEnvironment(Environments.Production)
                .ConfigureServices((context, services) =>
                {
                    services.AddRouting();
                    services.AddForwardedJwtBearer(Issuer, Audience, context.Configuration, context.HostingEnvironment);

                    // Configure (not PostConfigure) so the handler is in place before the bearer
                    // post-configure step builds the configuration manager from it.
                    services.Configure<JwtBearerOptions>(
                        JwtBearerDefaults.AuthenticationScheme,
                        options => options.BackchannelHttpHandler = backchannel);
                })
                .Configure(MapProbe))
            .StartAsync();
    }

    /// <summary>
    /// Sends <paramref name="token"/> as a bearer token to the probe endpoint, which authenticates the
    /// request with the host's default bearer scheme: 200 when the token validates, 401 otherwise (the
    /// body carries the failure message).
    /// </summary>
    internal static async Task<(HttpStatusCode Status, string Body)> ProbeAsync(IHost host, string token)
    {
        using var client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ProbePath, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Every message in an exception chain, including aggregated inner exceptions.</summary>
    internal static string AllMessages(Exception exception)
    {
        var builder = new StringBuilder();
        var pending = new Stack<Exception>();
        pending.Push(exception);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            builder.Append(current.GetType().FullName).Append(": ").AppendLine(current.Message);
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    pending.Push(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                pending.Push(current.InnerException);
            }
        }

        return builder.ToString();
    }

    private static void MapProbe(IApplicationBuilder app)
    {
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapGet(ProbePath, async context =>
        {
            var result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            context.Response.StatusCode = result.Succeeded ? StatusCodes.Status200OK : StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync(result.Succeeded
                ? "ok"
                : result.Failure?.Message ?? "no token");
        }));
    }

    private static TestKeyPair CreateRsa(int keySizeInBits)
    {
        using var rsa = RSA.Create(keySizeInBits);
        return new TestKeyPair(rsa.ExportPkcs8PrivateKeyPem(), rsa.ExportSubjectPublicKeyInfoPem());
    }

    private static TestKeyPair CreateEc(ECCurve curve)
    {
        using var ecdsa = ECDsa.Create(curve);
        return new TestKeyPair(ecdsa.ExportPkcs8PrivateKeyPem(), ecdsa.ExportSubjectPublicKeyInfoPem());
    }
}

/// <summary>Collects every log entry a host writes, for asserting on startup warnings.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<(string Category, LogLevel Level, string Message)> _entries = new();

    internal IReadOnlyList<(string Category, LogLevel Level, string Message)> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(
        string category,
        ConcurrentQueue<(string Category, LogLevel Level, string Message)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Enqueue((category, logLevel, formatter(state, exception)));
    }
}
