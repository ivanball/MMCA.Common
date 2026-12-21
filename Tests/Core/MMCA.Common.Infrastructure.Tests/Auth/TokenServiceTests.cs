using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Auth;

public sealed class TokenServiceTests : IDisposable
{
    private static readonly string Base64Secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

    // HS256 is stated rather than inherited: RS256 is the default, so a settings object meant to
    // exercise the symmetric path selects it explicitly.
    private static readonly JwtSettings Settings = new()
    {
        SigningAlgorithm = JwtSigningAlgorithm.HS256,
        SecretForKey = Base64Secret,
        Issuer = "https://test-issuer",
        Audience = "test-audience",
        AccessTokenExpirationMinutes = 30,
        RefreshTokenExpirationDays = 7
    };

    // What a host that declared no role to permission grants resolves: it grants nothing, so its
    // tokens carry no permission claims.
    private static readonly IPermissionRegistry NoPermissions = new PermissionRegistryBuilder().Build();

    private readonly TokenService _sut = new(Options.Create(Settings), NoPermissions, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);

    public void Dispose() => _sut.Dispose();

    // ── GenerateAccessToken ──
    [Fact]
    public void GenerateAccessToken_ReturnsValidJwt()
    {
        var token = _sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");

        var handler = new JwtSecurityTokenHandler();
        handler.CanReadToken(token).Should().BeTrue();

        var jwt = handler.ReadJwtToken(token);
        jwt.Issuer.Should().Be(Settings.Issuer);
        jwt.Audiences.Should().Contain(Settings.Audience);
        jwt.Claims.Should().Contain(c => c.Type == ClaimTypes.Email && c.Value == "user@test.com");
        jwt.Claims.Should().Contain(c => c.Type == ClaimTypes.Role && c.Value == "Manager");
        jwt.Claims.Should().Contain(c => c.Type == JwtRegisteredClaimNames.Sub && c.Value == "1");
        jwt.Claims.Should().Contain(c => c.Type == JwtRegisteredClaimNames.Jti);
        jwt.Claims.Should().Contain(c => c.Type == JwtRegisteredClaimNames.Iat);
    }

    [Fact]
    public void GenerateAccessToken_SetsCorrectExpiration()
    {
        var before = DateTime.UtcNow;
        var token = _sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");
        var after = DateTime.UtcNow;

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.ValidTo.Should().BeAfter(before.AddMinutes(Settings.AccessTokenExpirationMinutes - 1));
        jwt.ValidTo.Should().BeBefore(after.AddMinutes(Settings.AccessTokenExpirationMinutes + 1));
    }

    [Fact]
    public void GenerateAccessToken_WithAdditionalClaims_IncludesThem()
    {
        var speakerId = Guid.NewGuid();
        var additionalClaims = new[] { new Claim("speaker_id", speakerId.ToString()) };
        var token = _sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User", additionalClaims);

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.Claims.Should().Contain(c => c.Type == "speaker_id" && c.Value == speakerId.ToString());
    }

    // The token carries the role's permissions so a client can gate its own surface on a capability
    // instead of a role name. Ordinal ordering keeps the same role producing the same token shape.
    [Fact]
    public void GenerateAccessToken_EmitsOnePermissionClaimPerGrantedPermission_Ordered()
    {
        var registry = new PermissionRegistryBuilder()
            .Grant("Manager", "sessions:manage", "notifications:manage")
            .Build();
        using var sut = new TokenService(Options.Create(Settings), registry, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);

        var token = sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.Claims.Where(c => c.Type == AuthClaimTypes.Permission).Select(c => c.Value)
            .Should().Equal("notifications:manage", "sessions:manage");
    }

    [Fact]
    public void GenerateAccessToken_WithUnconfiguredRegistry_EmitsNoPermissionClaims()
    {
        var token = _sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.Claims.Should().NotContain(c => c.Type == AuthClaimTypes.Permission);
    }

    [Fact]
    public void GenerateAccessToken_ForARoleTheRegistryDoesNotKnow_EmitsNoPermissionClaims()
    {
        var registry = new PermissionRegistryBuilder()
            .Grant("Manager", "sessions:manage")
            .Build();
        using var sut = new TokenService(Options.Create(Settings), registry, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);

        var token = sut.GenerateAccessToken(1, "user@test.com", "Member", "Test User");

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.Claims.Should().NotContain(c => c.Type == AuthClaimTypes.Permission);
    }

    [Fact]
    public void GenerateAccessToken_WhenAdditionalClaimsRepeatAPermission_DoesNotDuplicateIt()
    {
        var registry = new PermissionRegistryBuilder()
            .Grant("Manager", "sessions:manage")
            .Build();
        using var sut = new TokenService(Options.Create(Settings), registry, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);
        var additionalClaims = new[] { new Claim(AuthClaimTypes.Permission, "sessions:manage") };

        var token = sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User", additionalClaims);

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.Claims.Where(c => c.Type == AuthClaimTypes.Permission).Select(c => c.Value)
            .Should().Equal("sessions:manage");
    }

    [Fact]
    public void GenerateAccessToken_WithoutAdditionalClaims_OmitsExtraClaims()
    {
        var token = _sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.Claims.Should().NotContain(c => c.Type == "speaker_id");
    }

    // ── GenerateRefreshToken ──
    [Fact]
    public void GenerateRefreshToken_ReturnsValidBase64()
    {
        var token = _sut.GenerateRefreshToken();

        var act = () => Convert.FromBase64String(token);
        act.Should().NotThrow();
        Convert.FromBase64String(token).Should().HaveCount(64);
    }

    [Fact]
    public void GenerateRefreshToken_ReturnsDifferentTokensOnEachCall()
    {
        var token1 = _sut.GenerateRefreshToken();
        var token2 = _sut.GenerateRefreshToken();

        token1.Should().NotBe(token2);
    }

    // ── Token lifetimes ──
    [Fact]
    public void Lifetimes_DeriveFromJwtSettings()
    {
        var settings = new JwtSettings
        {
            SigningAlgorithm = JwtSigningAlgorithm.HS256,
            SecretForKey = Base64Secret,
            Issuer = "https://test-issuer",
            Audience = "test-audience",
            AccessTokenExpirationMinutes = 45,
            RefreshTokenExpirationDays = 10
        };
        using var service = new TokenService(Options.Create(settings), NoPermissions, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);

        service.AccessTokenLifetime.Should().Be(TimeSpan.FromMinutes(45));
        service.RefreshTokenLifetime.Should().Be(TimeSpan.FromDays(10));
    }

    // ── GetPrincipalFromExpiredToken ──
    [Fact]
    public void GetPrincipalFromExpiredToken_ValidToken_ReturnsPrincipal()
    {
        var token = _sut.GenerateAccessToken(42, "user@test.com", "Member", "Test Member");

        var principal = _sut.GetPrincipalFromExpiredToken(token);

        principal.Should().NotBeNull();
        // JwtSecurityTokenHandler maps the inbound `sub` onto NameIdentifier, which is exactly
        // why every framework reader goes through ClaimsPrincipalExtensions, not one claim name.
        principal!.GetUserId().Should().Be(42);
    }

    [Fact]
    public void GetPrincipalFromExpiredToken_InvalidToken_ReturnsNull()
    {
        var result = _sut.GetPrincipalFromExpiredToken("not-a-jwt-token");

        result.Should().BeNull();
    }

    [Fact]
    public void GetPrincipalFromExpiredToken_TokenWithWrongIssuer_ReturnsNull()
    {
        var wrongSettings = new JwtSettings
        {
            SigningAlgorithm = JwtSigningAlgorithm.HS256,
            SecretForKey = Base64Secret,
            Issuer = "https://wrong-issuer",
            Audience = Settings.Audience,
            AccessTokenExpirationMinutes = 30
        };
        using var wrongService = new TokenService(Options.Create(wrongSettings), NoPermissions, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);
        var token = wrongService.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");

        var result = _sut.GetPrincipalFromExpiredToken(token);

        result.Should().BeNull();
    }

    [Fact]
    public void GetPrincipalFromExpiredToken_TokenWithWrongSigningKey_ReturnsNull()
    {
        var differentSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        var wrongSettings = new JwtSettings
        {
            SigningAlgorithm = JwtSigningAlgorithm.HS256,
            SecretForKey = differentSecret,
            Issuer = Settings.Issuer,
            Audience = Settings.Audience,
            AccessTokenExpirationMinutes = 30
        };
        using var wrongService = new TokenService(Options.Create(wrongSettings), NoPermissions, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);
        var token = wrongService.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");

        var result = _sut.GetPrincipalFromExpiredToken(token);

        result.Should().BeNull();
    }

    // ── GetPrincipalFromExpiredToken: only token-shaped failures stay silent ──
    [Fact]
    public void GetPrincipalFromExpiredToken_WhenValidationFailsWithANonTokenException_ReturnsNullAndLogsOneWarning()
    {
        var logger = CreateEnabledLogger();
        using var sut = new TokenService(Options.Create(Settings), NoPermissions, TimeProvider.System, jwksSettings: null, logger: logger.Object);
        string token = CreateSignedTokenWithTwoActorClaims();

        // Precondition: the handler itself rejects this correctly signed token with an exception that
        // is neither a SecurityTokenException nor an ArgumentException (two actor claims).
        Exception? thrown = CaptureHandlerException(token);
        thrown.Should().NotBeNull("the handler must fail on this token for the test to mean anything");
        thrown.Should().NotBeAssignableTo<SecurityTokenException>().And.NotBeAssignableTo<ArgumentException>();

        var principal = sut.GetPrincipalFromExpiredToken(token);

        principal.Should().BeNull();
        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once,
            "an unexpected validation failure must be visible, not swallowed");
    }

    [Fact]
    public void GetPrincipalFromExpiredToken_WithAMalformedToken_ReturnsNullWithoutLoggingAtWarningOrAbove()
    {
        var logger = CreateEnabledLogger();
        using var sut = new TokenService(Options.Create(Settings), NoPermissions, TimeProvider.System, jwksSettings: null, logger: logger.Object);

        var principal = sut.GetPrincipalFromExpiredToken("not-a-jwt-token");

        principal.Should().BeNull();
        logger.Verify(
            l => l.Log(
                It.Is<LogLevel>(level => level >= LogLevel.Warning),
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never,
            "a malformed token is an ordinary refusal, not a diagnostic event");
    }

    private static Mock<ILogger<TokenService>> CreateEnabledLogger()
    {
        var logger = new Mock<ILogger<TokenService>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        return logger;
    }

    private static SymmetricSecurityKey SettingsKey() => new(Convert.FromBase64String(Base64Secret));

    private static string CreateSignedTokenWithTwoActorClaims()
    {
        var handler = new JwtSecurityTokenHandler();
        string firstActor = handler.WriteToken(new JwtSecurityToken(issuer: "actor-one"));
        string secondActor = handler.WriteToken(new JwtSecurityToken(issuer: "actor-two"));
        var now = DateTime.UtcNow;

        return handler.WriteToken(new JwtSecurityToken(
            issuer: Settings.Issuer,
            audience: Settings.Audience,
            claims: [new Claim(JwtRegisteredClaimNames.Sub, "1"), new Claim("actort", firstActor), new Claim("actort", secondActor)],
            notBefore: now,
            expires: now.AddMinutes(5),
            signingCredentials: new SigningCredentials(SettingsKey(), SecurityAlgorithms.HmacSha256)));
    }

    private static Exception? CaptureHandlerException(string token)
    {
        var parameters = new TokenValidationParameters
        {
            ValidIssuer = Settings.Issuer,
            ValidAudience = Settings.Audience,
            IssuerSigningKey = SettingsKey(),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
#pragma warning disable CA5404 // Mirrors TokenService: lifetime is not validated on the refresh path.
            ValidateLifetime = false,
#pragma warning restore CA5404
        };

        try
        {
            new JwtSecurityTokenHandler().ValidateToken(token, parameters, out _);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    // ── RS256 path ──
    private static (string PrivatePem, string PublicPem) GenerateRsaKeyPair()
    {
        using var rsa = RSA.Create(2048);
        return (rsa.ExportRSAPrivateKeyPem(), rsa.ExportSubjectPublicKeyInfoPem());
    }

    private static IOptions<JwtSettings> CreateRsaSettings(string privatePem, string? publicPem = null) =>
        Options.Create(new JwtSettings
        {
            SigningAlgorithm = JwtSigningAlgorithm.RS256,
            RsaPrivateKeyPem = privatePem,
            RsaPublicKeyPem = publicPem,
            Issuer = "https://test-issuer",
            Audience = "test-audience",
            AccessTokenExpirationMinutes = 30,
            RefreshTokenExpirationDays = 7,
        });

    [Fact]
    public void Constructor_Rs256_WithoutPrivateKey_Throws()
    {
        var settings = new JwtSettings
        {
            SigningAlgorithm = JwtSigningAlgorithm.RS256,
            Issuer = "https://test-issuer",
            Audience = "test-audience",
            AccessTokenExpirationMinutes = 30,
        };

        var act = () => new TokenService(Options.Create(settings), NoPermissions, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*RsaPrivateKeyPem is required*");
    }

    [Fact]
    public void Constructor_Hs256_WithoutSecretForKey_Throws()
    {
        var settings = new JwtSettings
        {
            SigningAlgorithm = JwtSigningAlgorithm.HS256,
            SecretForKey = string.Empty,
            Issuer = "https://test-issuer",
            Audience = "test-audience",
            AccessTokenExpirationMinutes = 30,
        };

        var act = () => new TokenService(Options.Create(settings), NoPermissions, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*SecretForKey is required*");
    }

    [Fact]
    public void GenerateAccessToken_Rs256_ProducesRs256Header()
    {
        var (privatePem, publicPem) = GenerateRsaKeyPair();
        using var sut = new TokenService(CreateRsaSettings(privatePem, publicPem), NoPermissions, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);

        var token = sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.Header.Alg.Should().Be(SecurityAlgorithms.RsaSha256);
        jwt.Issuer.Should().Be("https://test-issuer");
        jwt.Claims.Should().Contain(c => c.Type == JwtRegisteredClaimNames.Sub && c.Value == "1");
    }

    [Fact]
    public void GetPrincipalFromExpiredToken_Rs256_RoundTripsValidToken()
    {
        var (privatePem, publicPem) = GenerateRsaKeyPair();
        using var sut = new TokenService(CreateRsaSettings(privatePem, publicPem), NoPermissions, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);

        var token = sut.GenerateAccessToken(42, "user@test.com", "Member", "Test Member");
        var principal = sut.GetPrincipalFromExpiredToken(token);

        principal.Should().NotBeNull();
        // JwtSecurityTokenHandler maps the inbound `sub` onto NameIdentifier, which is exactly
        // why every framework reader goes through ClaimsPrincipalExtensions, not one claim name.
        principal!.GetUserId().Should().Be(42);
    }

    [Fact]
    public void GetPrincipalFromExpiredToken_Rs256_RejectsHs256Token()
    {
        // An attacker who learns the public key must not be able to forge a token by signing
        // it with HS256 using the public key as the symmetric secret. The validator pins
        // ValidAlgorithms = [RsaSha256] so HS256 tokens are rejected even if the bytes match.
        var (privatePem, publicPem) = GenerateRsaKeyPair();
        using var rsaService = new TokenService(CreateRsaSettings(privatePem, publicPem), NoPermissions, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);

        var hmacSettings = new JwtSettings
        {
            SigningAlgorithm = JwtSigningAlgorithm.HS256,
            SecretForKey = Base64Secret,
            Issuer = "https://test-issuer",
            Audience = "test-audience",
            AccessTokenExpirationMinutes = 30,
        };
        using var hmacService = new TokenService(Options.Create(hmacSettings), NoPermissions, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);
        var hmacToken = hmacService.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");

        var principal = rsaService.GetPrincipalFromExpiredToken(hmacToken);

        principal.Should().BeNull();
    }

    // ── sub is the only identifier claim ──
    [Fact]
    public void GenerateAccessToken_EmitsNoDuplicateUserIdClaim()
    {
        var token = _sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.Claims.Should().NotContain(
            c => string.Equals(c.Type, "user_id", StringComparison.Ordinal),
            "two claims carrying one identity can disagree, and every reader then has to know both names");
        jwt.Claims.Should().ContainSingle(c => c.Type == JwtRegisteredClaimNames.Sub);
    }

    // ── kid ──
    [Fact]
    public void GenerateAccessToken_Rs256_StampsTheJwksKeyIdOnTheHeader()
    {
        var (privatePem, publicPem) = GenerateRsaKeyPair();
        var jwks = new JwksSettings { Enabled = true, KeyId = "identity-2026-07", RsaPublicKeyPem = publicPem };
        using var sut = new TokenService(CreateRsaSettings(privatePem, publicPem), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance, Options.Create(jwks));

        var token = sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.Header.Kid.Should().Be("identity-2026-07");
    }

    // The point of the kid is that it names a key in the document the JWKS endpoint publishes. A
    // mismatch between the two is invisible until a cross-service validator cannot resolve the key.
    [Fact]
    public void GenerateAccessToken_Rs256_KeyIdMatchesTheKeyThePublishedJwksAdvertises()
    {
        var (privatePem, publicPem) = GenerateRsaKeyPair();
        var jwks = new JwksSettings { Enabled = true, KeyId = "identity-2026-07", RsaPublicKeyPem = publicPem };
        using var sut = new TokenService(CreateRsaSettings(privatePem, publicPem), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance, Options.Create(jwks));
        var provider = new RsaJwksProvider(Options.Create(jwks));

        var jwt = new JwtSecurityTokenHandler()
            .ReadJwtToken(sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User"));

        var published = provider.GetJsonWebKeySet().Keys.Should().ContainSingle().Subject;
        jwt.Header.Kid.Should().Be(published.Kid);
    }

    [Fact]
    public void GenerateAccessToken_Hs256_EmitsNoKeyId()
    {
        var token = _sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.Header.Kid.Should().BeNull("a symmetric deployment publishes no key set to select from");
    }

    [Fact]
    public void GetPrincipalFromExpiredToken_Rs256_StillValidatesAKidCarryingToken()
    {
        var (privatePem, publicPem) = GenerateRsaKeyPair();
        var jwks = new JwksSettings { Enabled = true, KeyId = "identity-2026-07", RsaPublicKeyPem = publicPem };
        using var sut = new TokenService(CreateRsaSettings(privatePem, publicPem), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance, Options.Create(jwks));

        var token = sut.GenerateAccessToken(42, "user@test.com", "Member", "Test Member");

        sut.GetPrincipalFromExpiredToken(token).Should().NotBeNull("the refresh flow is one of the validation paths");
    }

    // ── Rotation: a token signed with the previous key, published as an additional JWKS key ──
    [Fact]
    public void GetPrincipalFromExpiredToken_Rs256_AcceptsATokenSignedWithAnAdditionalPublishedKey()
    {
        var (previousPrivate, previousPublic) = GenerateRsaKeyPair();
        var (currentPrivate, currentPublic) = GenerateRsaKeyPair();

        var before = new JwksSettings { Enabled = true, KeyId = "identity-2026-07", RsaPublicKeyPem = previousPublic };
        using var beforeRotation = new TokenService(CreateRsaSettings(previousPrivate, previousPublic), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance, Options.Create(before));
        var tokenFromBeforeRotation = beforeRotation.GenerateAccessToken(42, "user@test.com", "Member", "Test Member");

        var after = new JwksSettings
        {
            Enabled = true,
            KeyId = "identity-2026-11",
            RsaPublicKeyPem = currentPublic,
            AdditionalKeys = [new JwksAdditionalKey { KeyId = "identity-2026-07", RsaPublicKeyPem = previousPublic }],
        };
        using var afterRotation = new TokenService(CreateRsaSettings(currentPrivate, currentPublic), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance, Options.Create(after));

        afterRotation.GetPrincipalFromExpiredToken(tokenFromBeforeRotation).Should().NotBeNull(
            "the refresh flow must accept a token the previous key signed while that key is still published");

        var fresh = new JwtSecurityTokenHandler().ReadJwtToken(afterRotation.GenerateAccessToken(1, "user@test.com", "Member", "Test Member"));
        fresh.Header.Kid.Should().Be("identity-2026-11", "signing stays on the current key");
    }

    [Fact]
    public void GetPrincipalFromExpiredToken_Rs256_WithoutTheAdditionalKey_RejectsTheOldKeysToken()
    {
        var (previousPrivate, previousPublic) = GenerateRsaKeyPair();
        var (currentPrivate, currentPublic) = GenerateRsaKeyPair();

        using var beforeRotation = new TokenService(CreateRsaSettings(previousPrivate, previousPublic), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance);
        var tokenFromBeforeRotation = beforeRotation.GenerateAccessToken(42, "user@test.com", "Member", "Test Member");

        using var afterRotation = new TokenService(CreateRsaSettings(currentPrivate, currentPublic), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance, Options.Create(new JwksSettings { KeyId = "identity-2026-11" }));

        afterRotation.GetPrincipalFromExpiredToken(tokenFromBeforeRotation).Should().BeNull(
            "only a published key is trusted; a retired key that is no longer listed stops validating");
    }

    // The in-process validator (AddCommonAuthentication) builds its RsaSecurityKey from the public
    // PEM alone, so it carries no key id. A token that now names one must still validate against it,
    // or every deployed API would start rejecting its own issuer's tokens.
    [Fact]
    public void AKidCarryingToken_ValidatesAgainstAKeyWithNoKeyId()
    {
        var (privatePem, publicPem) = GenerateRsaKeyPair();
        var jwks = new JwksSettings { Enabled = true, KeyId = "identity-2026-07", RsaPublicKeyPem = publicPem };
        using var sut = new TokenService(CreateRsaSettings(privatePem, publicPem), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance, Options.Create(jwks));
        var token = sut.GenerateAccessToken(42, "user@test.com", "Member", "Test Member");

        using var validationRsa = RSA.Create();
        validationRsa.ImportFromPem(publicPem);
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = "https://test-issuer",
            ValidAudience = "test-audience",
            IssuerSigningKey = new RsaSecurityKey(validationRsa),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
        };

        var act = () => new JwtSecurityTokenHandler().ValidateToken(token, parameters, out _);

        act.Should().NotThrow();
    }

    [Fact]
    public void Rs256_WithoutExplicitPublicKey_DerivesFromPrivateKey()
    {
        // When RsaPublicKeyPem is omitted, the service derives the public parameters from the
        // private key so the issuer can still self-validate (refresh-token flow).
        var (privatePem, _) = GenerateRsaKeyPair();
        using var sut = new TokenService(CreateRsaSettings(privatePem, publicPem: null), NoPermissions, timeProvider: TimeProvider.System, logger: NullLogger<TokenService>.Instance);

        var token = sut.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");
        var principal = sut.GetPrincipalFromExpiredToken(token);

        principal.Should().NotBeNull();
    }

    // ── Two services over one key in one process ──
    // The signing library caches its signature providers process-wide, keyed by the key, and two
    // services built from the same PEM present the same key to that cache. Disposing the first must
    // not leave the second signing or validating through a provider over the disposed key. Each test
    // generates its own key pair, so no other test can have put a provider for it in the cache.
    [Fact]
    public void Rs256_TwoServicesFromTheSameKey_TheSecondSignsAfterTheFirstIsDisposed()
    {
        var (privatePem, publicPem) = GenerateRsaKeyPair();
        using (var first = new TokenService(CreateRsaSettings(privatePem, publicPem), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance))
        {
            first.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");
        }

        using var second = new TokenService(CreateRsaSettings(privatePem, publicPem), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance);

        var act = () => second.GenerateAccessToken(2, "other@test.com", "Member", "Other User");

        var token = act.Should().NotThrow("the second service owns a live key of its own").Subject;
        new JwtSecurityTokenHandler().ReadJwtToken(token).Claims
            .Should().Contain(c => c.Type == JwtRegisteredClaimNames.Sub && c.Value == "2");
    }

    [Fact]
    public void Rs256_TwoServicesFromTheSameKey_TheSecondValidatesAfterTheFirstIsDisposed()
    {
        var (privatePem, publicPem) = GenerateRsaKeyPair();
        string token;
        using (var first = new TokenService(CreateRsaSettings(privatePem, publicPem), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance))
        {
            token = first.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");
            first.GetPrincipalFromExpiredToken(token).Should().NotBeNull("the first service reads its own token");
        }

        using var second = new TokenService(CreateRsaSettings(privatePem, publicPem), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance);

        second.GetPrincipalFromExpiredToken(token).Should().NotBeNull(
            "a token signed with the shared key stays readable by the service still running");
    }

    // The same pair for the other two asymmetric algorithms. PS256 wraps an RSA key like RS256 under a
    // different algorithm name; ES384 goes through the ECDsa key type, a separate branch of the key wrap.
    [Fact]
    public void Ps256_TwoServicesFromTheSameKey_TheSecondSignsAfterTheFirstIsDisposed() =>
        AssertTheSecondSignsAfterTheFirstIsDisposed(JwtSigningAlgorithm.PS256);

    [Fact]
    public void Ps256_TwoServicesFromTheSameKey_TheSecondValidatesAfterTheFirstIsDisposed() =>
        AssertTheSecondValidatesAfterTheFirstIsDisposed(JwtSigningAlgorithm.PS256);

    [Fact]
    public void Es384_TwoServicesFromTheSameKey_TheSecondSignsAfterTheFirstIsDisposed() =>
        AssertTheSecondSignsAfterTheFirstIsDisposed(JwtSigningAlgorithm.ES384);

    [Fact]
    public void Es384_TwoServicesFromTheSameKey_TheSecondValidatesAfterTheFirstIsDisposed() =>
        AssertTheSecondValidatesAfterTheFirstIsDisposed(JwtSigningAlgorithm.ES384);

    private static void AssertTheSecondSignsAfterTheFirstIsDisposed(JwtSigningAlgorithm algorithm)
    {
        var key = GenerateAsymmetricKeyPair(algorithm);
        using (var first = new TokenService(CreateAsymmetricSettings(algorithm, key), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance))
        {
            first.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");
        }

        using var second = new TokenService(CreateAsymmetricSettings(algorithm, key), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance);

        var act = () => second.GenerateAccessToken(2, "other@test.com", "Member", "Other User");

        var token = act.Should().NotThrow("the second service owns a live key of its own").Subject;
        new JwtSecurityTokenHandler().ReadJwtToken(token).Claims
            .Should().Contain(c => c.Type == JwtRegisteredClaimNames.Sub && c.Value == "2");
    }

    private static void AssertTheSecondValidatesAfterTheFirstIsDisposed(JwtSigningAlgorithm algorithm)
    {
        var key = GenerateAsymmetricKeyPair(algorithm);
        string token;
        using (var first = new TokenService(CreateAsymmetricSettings(algorithm, key), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance))
        {
            token = first.GenerateAccessToken(1, "user@test.com", "Manager", "Test User");
            first.GetPrincipalFromExpiredToken(token).Should().NotBeNull("the first service reads its own token");
        }

        using var second = new TokenService(CreateAsymmetricSettings(algorithm, key), NoPermissions, TimeProvider.System, NullLogger<TokenService>.Instance);

        second.GetPrincipalFromExpiredToken(token).Should().NotBeNull(
            "a token signed with the shared key stays readable by the service still running");
    }

    // A fresh key per test, so no other test can have put a provider for it in the cache. PS256 takes
    // an RSA key at the 3072-bit default minimum; ES384 takes a P-384 key (as in
    // TokenServiceSigningAlgorithmTests).
    private static (string PrivatePem, string PublicPem) GenerateAsymmetricKeyPair(JwtSigningAlgorithm algorithm)
    {
        if (algorithm == JwtSigningAlgorithm.ES384)
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            return (ecdsa.ExportPkcs8PrivateKeyPem(), ecdsa.ExportSubjectPublicKeyInfoPem());
        }

        using var rsa = RSA.Create(3072);
        return (rsa.ExportPkcs8PrivateKeyPem(), rsa.ExportSubjectPublicKeyInfoPem());
    }

    private static IOptions<JwtSettings> CreateAsymmetricSettings(JwtSigningAlgorithm algorithm, (string PrivatePem, string PublicPem) key)
    {
        var usesEcKey = algorithm == JwtSigningAlgorithm.ES384;
        return Options.Create(new JwtSettings
        {
            SigningAlgorithm = algorithm,
            RsaPrivateKeyPem = usesEcKey ? null : key.PrivatePem,
            RsaPublicKeyPem = usesEcKey ? null : key.PublicPem,
            EcPrivateKeyPem = usesEcKey ? key.PrivatePem : null,
            EcPublicKeyPem = usesEcKey ? key.PublicPem : null,
            Issuer = "https://test-issuer",
            Audience = "test-audience",
            AccessTokenExpirationMinutes = 30,
            RefreshTokenExpirationDays = 7,
        });
    }
}
