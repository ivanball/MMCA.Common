using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace MMCA.Common.Aspire.Hosting;

/// <summary>
/// AppHost helpers for the settings of a background hop on the local stack: one generated, persisted
/// key every service signs its origins with, the signing settings themselves, and the switch that turns
/// the anonymous per-address window off.
/// <para>
/// A background hop (a broker message, an outbox row, an internal-command row) carries an HMAC over the
/// identity it restores, so a party that can write to the broker or a service database cannot run a
/// handler as a user or permission set it picks. Every service that publishes, consumes or drains needs
/// the same key. A deployment brings its own from its secret store.
/// </para>
/// <para>
/// This package does not reference MMCA.Common.Infrastructure or MMCA.Common.API, so the names are
/// internal mirrors of <c>OriginSigningSettings</c> and <c>RateLimitingSettings</c>; the hosting tests
/// bind them through those types.
/// </para>
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "False positive: with multiple extension(T) blocks in one static class, CA1708 flags the compiler-generated grouping members as case-colliding. No user-visible identifier differs only by case.")]
public static class OriginSigningExtensions
{
    /// <summary>
    /// The default parameter name. It is the user-secrets slot existing AppHosts already persist the
    /// key under, so adopting the helper regenerates no developer key.
    /// </summary>
    public const string DefaultSigningKeyParameterName = "origin-signing-key";

    private const string SigningSection = "MessageBus:OriginSigning";
    private const string LocalKeyId = "local";

    extension(IDistributedApplicationBuilder builder)
    {
        /// <summary>
        /// Adds the origin signing key as a secret parameter whose value, when configuration supplies
        /// none, is generated (64 letters and digits) and persisted to the AppHost's user secrets, so
        /// it survives restarts and never sits in source.
        /// </summary>
        /// <param name="name">The parameter name (defaults to <see cref="DefaultSigningKeyParameterName"/>).</param>
        /// <returns>The parameter resource builder.</returns>
        public IResourceBuilder<ParameterResource> AddOriginSigningKey(string name = DefaultSigningKeyParameterName)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);

            return builder.AddParameter(
                name,
                new GenerateParameterDefault { MinLength = 64, Special = false },
                secret: true,
                persist: true);
        }
    }

    extension<TService>(IResourceBuilder<TService> service)
        where TService : IResourceWithEnvironment
    {
        /// <summary>
        /// Signs the origins this service writes and verifies the ones it restores, refusing an unsigned
        /// or altered one from <paramref name="enforceAfter"/> on. Before that instant an unsigned origin
        /// (a row a build without the key left in a local database) still runs, with a warning.
        /// </summary>
        /// <param name="signingKey">The parameter <c>AddOriginSigningKey</c> returned, the same for every service.</param>
        /// <param name="enforceAfter">The instant enforcement starts, the one the deployment uses.</param>
        /// <returns>The same service resource builder, for chaining.</returns>
        public IResourceBuilder<TService> WithOriginSigning(
            IResourceBuilder<ParameterResource> signingKey,
            DateTimeOffset enforceAfter)
        {
            ArgumentNullException.ThrowIfNull(service);
            ArgumentNullException.ThrowIfNull(signingKey);

            return service
                .WithEnvironment(IdentityLinkExtensions.EnvironmentKey(SigningSection, $"Keys__{LocalKeyId}"), signingKey)
                .WithEnvironment(IdentityLinkExtensions.EnvironmentKey(SigningSection, "CurrentKeyId"), LocalKeyId)
                .WithEnvironment(IdentityLinkExtensions.EnvironmentKey(SigningSection, "Mode"), "Enforce")
                .WithEnvironment(
                    IdentityLinkExtensions.EnvironmentKey(SigningSection, "EnforceAfterUtc"),
                    enforceAfter.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Turns the service's anonymous per-address rate limit off, for a service whose anonymous
        /// traffic is already metered per visitor where it enters (the gateway's edge limiter).
        /// </summary>
        /// <returns>The same service resource builder, for chaining.</returns>
        public IResourceBuilder<TService> WithoutAnonymousRateLimit()
        {
            ArgumentNullException.ThrowIfNull(service);

            return service.WithEnvironment(IdentityLinkExtensions.EnvironmentKey("RateLimiting", "AnonymousPermitLimit"), "0");
        }
    }
}
