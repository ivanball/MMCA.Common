using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using MMCA.Common.API.Authorization;
using MMCA.Common.API.Startup.Auth;
using MMCA.Common.Auth;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Notifications.Push;

namespace MMCA.Common.API.Startup;

public static partial class WebApplicationBuilderExtensions
{
    /// <summary>
    /// Configuration key that overrides <c>AddForwardedJwtBearer</c>'s secure-by-default
    /// <c>RequireHttpsMetadata</c>. Set it to <see langword="false"/> only for a deployment whose
    /// authority is genuinely plain HTTP (an internal-ingress h2c service URL), and record the
    /// justification beside the setting in the deployment template.
    /// </summary>
    public const string RequireHttpsMetadataConfigKey = "Authentication:JwtBearer:RequireHttpsMetadata";

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers JWT Bearer authentication that trusts an external Identity service's JWKS
        /// endpoint via OIDC-style authority discovery. Use this in extracted microservices
        /// (everything except the Identity service itself) so they validate tokens issued by
        /// the central Identity service without sharing a symmetric secret.
        /// <para>
        /// The <paramref name="authority"/> argument is the base URL of the Identity service
        /// (e.g. <c>http://identity</c>, resolved via Aspire service discovery). The JWT
        /// middleware fetches <c>{authority}/.well-known/openid-configuration</c> on first use,
        /// which in turn points at <c>/.well-known/jwks.json</c> served by <c>MapJwksEndpoint</c>.
        /// </para>
        /// </summary>
        /// <param name="authority">The Identity service base URL (no trailing slash).</param>
        /// <param name="audience">The expected JWT audience claim.</param>
        /// <param name="configuration">The application configuration, read for <see cref="RequireHttpsMetadataConfigKey"/>.</param>
        /// <param name="environment">The host environment, which decides the default when nothing overrides it.</param>
        /// <param name="requireHttpsMetadata">
        /// Whether the metadata fetch must use HTTPS. Resolved in three steps: this argument when it
        /// is not <see langword="null"/>, then <see cref="RequireHttpsMetadataConfigKey"/>, then
        /// <see langword="true"/> everywhere except Development. A resolved
        /// <see langword="false"/> outside Development is legal (an internal-ingress h2c authority
        /// is the reason it stays reachable) but logs one startup warning naming the config key.
        /// </param>
        public IServiceCollection AddForwardedJwtBearer(
            string authority,
            string audience,
            IConfiguration configuration,
            IHostEnvironment environment,
            bool? requireHttpsMetadata = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(authority);
            ArgumentException.ThrowIfNullOrWhiteSpace(audience);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentNullException.ThrowIfNull(environment);

            var resolvedRequireHttpsMetadata = requireHttpsMetadata
                ?? configuration.GetValue<bool?>(RequireHttpsMetadataConfigKey)
                ?? !environment.IsDevelopment();

            if (!resolvedRequireHttpsMetadata && !environment.IsDevelopment())
            {
                services.TryAddEnumerable(
                    ServiceDescriptor.Singleton<IStartupFilter, InsecureJwtMetadataWarningStartupFilter>());
            }

            return services.AddForwardedJwtBearerCore(authority, audience, resolvedRequireHttpsMetadata, ResolveHubPath(configuration));
        }

        private IServiceCollection AddForwardedJwtBearerCore(
            string authority,
            string audience,
            bool resolvedRequireHttpsMetadata,
            string hubPath)
        {
            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    options.Authority = authority;
                    options.Audience = audience;
                    options.RequireHttpsMetadata = resolvedRequireHttpsMetadata;

                    options.TokenValidationParameters = new()
                    {
                        ValidateIssuer = true,
                        ValidateAudience = true,
                        ValidateLifetime = true,
                        ValidateIssuerSigningKey = true,
                        // ValidIssuer is intentionally NOT set here. The JWT bearer
                        // middleware derives it from the OIDC discovery document's
                        // "issuer" field (served by MapOidcDiscoveryEndpoint). This
                        // avoids a mismatch: authority is whatever URL the AppHost or
                        // deployment injects (the gateway's https endpoint locally, the
                        // internal Identity app URL in Azure), which need not equal the
                        // token's iss claim (the public gateway URL).
                        ValidAudience = audience,
                        // Pin the signature algorithms to the asymmetric list (RS256, PS256,
                        // ES384). The JWKS path only ever validates Identity's asymmetric
                        // tokens, and each published key carries its own alg, so a rotation
                        // that changes the algorithm keeps validating. HS256 is never accepted
                        // here: a token signed with HMAC under a public key as the secret is
                        // refused, matching the in-process BuildValidationParameters path.
                        ValidAlgorithms = JwtAlgorithms.Asymmetric,
                        ClockSkew = JwtAlgorithms.ClockSkew,
                    };

                    // Same SignalR access_token query-string fallback as AddCommonAuthentication.
                    options.Events = HubAccessTokenEvents(hubPath);
                });

            services.AddAuthorizationPolicies();
            return services;
        }

        /// <summary>
        /// Registers JWT Bearer authentication and authorization policies, supporting both
        /// symmetric (HMAC-SHA256) and asymmetric (RS256, PS256, ES384) signing modes selected via
        /// <see cref="JwtSettings.SigningAlgorithm"/>.
        /// <para>
        /// In the default <see cref="JwtSigningAlgorithm.RS256"/> mode (and PS256), the validator loads
        /// the RSA public key from <see cref="JwtSettings.RsaPublicKeyPem"/>; in ES384 mode the P-384 key
        /// from <see cref="JwtSettings.EcPublicKeyPem"/>. In
        /// <see cref="JwtSigningAlgorithm.HS256"/> mode, a single-process monolith's validator uses
        /// the same Base64 HMAC secret as the issuer.
        /// For extracted services that should fetch the public key from the Identity
        /// service's JWKS endpoint at runtime, use <c>AddForwardedJwtBearer</c> instead.
        /// </para>
        /// <para>
        /// Startup also checks every configured key (the signing key, the validation key and any JWKS
        /// key): an EC key not on P-384 fails options validation in every environment; a key that cannot
        /// be read, or an RSA key below <c>Jwt:MinimumRsaKeySizeBits</c> (default 3072), fails it outside
        /// Development and logs one warning in Development.
        /// </para>
        /// </summary>
        public IServiceCollection AddCommonAuthentication(IConfiguration configuration)
        {
            services.AddOptions<JwtSettings>()
                .Bind(configuration.GetSection(JwtSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IValidateOptions<JwtSettings>, JwtKeyStrengthValidator>());
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IValidateOptions<JwksSettings>, JwksKeyStrengthValidator>());

            var hubPath = ResolveHubPath(configuration);

            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    var jwtSettings = configuration.GetSection(JwtSettings.SectionName).Get<JwtSettings>()
                        ?? throw new InvalidOperationException("JwtSettings section is not configured.");

                    // The Jwks section's additional keys are accepted too, so a token signed with the
                    // previous key keeps validating in-process across a signing-key rotation.
                    var jwksSettings = configuration.GetSection(JwksSettings.SectionName).Get<JwksSettings>();

                    options.TokenValidationParameters = BuildValidationParameters(jwtSettings, jwksSettings);

                    // SignalR WebSocket connections cannot send HTTP headers: the JWT is passed as
                    // an "access_token" query-string parameter instead, extracted here for hub paths.
                    options.Events = HubAccessTokenEvents(hubPath);
                });

            services.AddAuthorizationPolicies();

            return services;
        }
    }

    /// <summary>
    /// The notification hub path this host maps (<c>PushNotifications:HubPath</c>, default
    /// <c>/hubs/notifications</c>), read once per registration.
    /// </summary>
    private static string ResolveHubPath(IConfiguration configuration) =>
        configuration.GetSection(PushNotificationSettings.SectionName).Get<PushNotificationSettings>()?.HubPath
        ?? new PushNotificationSettings().HubPath;

    /// <summary>
    /// Bearer events that take the token from the <c>access_token</c> query parameter on a SignalR
    /// path, since a WebSocket upgrade cannot carry an <c>Authorization</c> header. A path counts as
    /// a hub path when it is under the configured <paramref name="hubPath"/>, or under the literal
    /// <c>/hubs</c> floor, so a host mapping further hubs there keeps working.
    /// </summary>
    private static JwtBearerEvents HubAccessTokenEvents(string hubPath) => new()
    {
        OnMessageReceived = context =>
        {
            var accessToken = context.Request.Query["access_token"];
            var path = context.HttpContext.Request.Path;
            if (!string.IsNullOrEmpty(accessToken)
                && (path.StartsWithSegments(hubPath, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase)))
            {
                context.Token = accessToken;
            }

            return Task.CompletedTask;
        },
    };

    /// <summary>
    /// Builds the <see cref="TokenValidationParameters"/> for the configured signing
    /// algorithm. Asymmetric deployments (RS256, the default, and PS256) load the public key from
    /// <see cref="JwtSettings.RsaPublicKeyPem"/>, ES384 from <see cref="JwtSettings.EcPublicKeyPem"/>;
    /// HS256 uses the Base64 HMAC secret. The validator pins
    /// <see cref="TokenValidationParameters.ValidAlgorithms"/> to the asymmetric list or to HS256, never
    /// both, so a token is only ever checked under its key's algorithm family (an HS256 token signed
    /// with the public key as the HMAC secret is refused), and allows a 30-second clock skew.
    /// <para>
    /// In asymmetric mode every <see cref="JwksSettings.AdditionalKeys"/> entry is accepted alongside
    /// the current key, the same set <c>/.well-known/jwks.json</c> publishes, so a signing-key
    /// rotation (including one that changes the algorithm) does not reject the tokens the previous
    /// key signed. HS256 has no published keys.
    /// </para>
    /// </summary>
    internal static TokenValidationParameters BuildValidationParameters(JwtSettings jwtSettings, JwksSettings? jwksSettings = null)
    {
        var algorithm = jwtSettings.SigningAlgorithm;
        if (JwtAlgorithms.IsAsymmetric(algorithm))
        {
            var usesEcKey = JwtAlgorithms.UsesEcKey(algorithm);
            var publicKeyPem = usesEcKey ? jwtSettings.EcPublicKeyPem : jwtSettings.RsaPublicKeyPem;
            if (string.IsNullOrWhiteSpace(publicKeyPem))
            {
                throw new InvalidOperationException(
                    $"JwtSettings.{(usesEcKey ? nameof(JwtSettings.EcPublicKeyPem) : nameof(JwtSettings.RsaPublicKeyPem))} is required when SigningAlgorithm is {algorithm} and AddCommonAuthentication is used (in-process validation). For services that should fetch the public key via JWKS at runtime, use AddForwardedJwtBearer instead.");
            }

            return new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = jwtSettings.Issuer,
                ValidAudience = jwtSettings.Audience,
                IssuerSigningKey = JwtKeyMaterial.CreatePublicKey(algorithm, publicKeyPem, keyId: null),
                IssuerSigningKeys = jwksSettings?.CreateAdditionalValidationKeys() ?? [],
                ValidAlgorithms = JwtAlgorithms.Asymmetric,
                ClockSkew = JwtAlgorithms.ClockSkew,
            };
        }

        return new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSettings.Issuer,
            ValidAudience = jwtSettings.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(JwtSettings.DecodeHmacSigningKey(jwtSettings.SecretForKey)),
            ValidAlgorithms = JwtAlgorithms.Symmetric,
            ClockSkew = JwtAlgorithms.ClockSkew,
        };
    }
}
