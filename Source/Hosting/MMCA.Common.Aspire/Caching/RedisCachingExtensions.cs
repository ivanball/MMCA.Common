using Microsoft.AspNetCore.OutputCaching.StackExchangeRedis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MMCA.Common.Redis;
using StackExchange.Redis;

namespace MMCA.Common.Aspire.Caching;

/// <summary>
/// The framework-owned way to wire a host to Redis. Service hosts call these instead of Aspire's
/// <c>AddRedisDistributedCache</c> / <c>AddRedisClient</c> / <c>AddStackExchangeRedisOutputCache</c>
/// directly, because the raw Aspire integrations register a health check that is fatal to readiness.
/// <para>
/// Why this wrapper exists (production incident, 2026-09-02). Aspire's Redis integrations register
/// the <c>AspNetCore.HealthChecks.Redis</c> check under the name <c>StackExchange.Redis</c> with NO
/// tags. The readiness endpoint from <c>MapDefaultEndpoints()</c> includes every check that is not
/// tagged <c>live</c> or <c>optional</c>, so an untagged check silently gates readiness. That check
/// issues <c>CLUSTER INFO</c> whenever the client detects a clustered server, and Azure Managed Redis
/// (Enterprise tier, port 10000) is detected as a cluster by StackExchange.Redis 3.x, which refuses
/// the command without admin mode. Every probe therefore threw, every replica reported not ready,
/// and the platform stopped routing traffic the applications were perfectly able to serve.
/// </para>
/// <para>
/// The fix is structural rather than a tag patch on someone else's registration: the Aspire checks
/// are switched off at the source (<c>DisableHealthChecks</c>) and Common contributes its own
/// PING-only check, named <c>redis</c> and tagged <see cref="HealthCheckTags.Optional"/>, from
/// <c>AddInfrastructureHealthChecks()</c>. A cache the application degrades gracefully without must
/// be visible on <c>/health</c> and invisible to <c>/health/ready</c>.
/// </para>
/// <para>
/// A Redis configurator registered through <c>AddRedisConfigurationOptionsConfigurator</c>
/// (MMCA.Common.Infrastructure; for example the Entra token login of
/// <c>AddAzureRedisEntraAuthentication</c>) reaches the one connection these calls open: the client
/// reads its options from the options pipeline the configurator registration post-configures, and the
/// distributed cache and the output-cache store both ride that client's
/// <c>IConnectionMultiplexer</c> instead of connecting on their own. With none registered, the
/// connection is made from the connection string alone.
/// </para>
/// <para>
/// A command gives up after two seconds unless the connection string names its own
/// <c>syncTimeout</c> or <c>asyncTimeout</c>, or a configurator sets one: an internal call must be
/// answered within five, so waiting for an unreachable cache may not use all of them.
/// </para>
/// </summary>
public static class RedisCachingExtensions
{
    /// <summary>
    /// The connection-string name every MMCA host uses for its Redis resource.
    /// </summary>
    public const string DefaultConnectionName = "redis";

    extension<TBuilder>(TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        /// <summary>
        /// Registers the Redis distributed cache and the <c>IConnectionMultiplexer</c> client when the
        /// named connection string is configured, with the Aspire health checks disabled so nothing
        /// untagged reaches readiness.
        /// <para>
        /// A no-op when the connection string is absent or blank: Redis is optional per host, and the
        /// in-memory cache fallback is the documented behavior for local runs and tests. Pair it with
        /// <c>AddCommonHybridCacheWhenRedisConfigured</c> (MMCA.Common.Infrastructure), the cache
        /// service over this distributed cache. The client is registered alongside the cache on
        /// purpose: the two-level cache keeps its prefix-invalidation generation tokens on it (without
        /// it an <c>ICacheInvalidating</c> command's invalidation reaches only the replica that ran
        /// the command), and the Redis distributed lock, the distributed rate limiter and the
        /// <c>redis</c> PING health check all resolve it.
        /// </para>
        /// </summary>
        /// <param name="connectionName">
        /// The connection-string name of the Redis resource. Defaults to
        /// <see cref="DefaultConnectionName"/>.
        /// </param>
        /// <returns>The same builder instance for chaining.</returns>
        public TBuilder AddRedisCaching(string connectionName = DefaultConnectionName)
        {
            var connectionString = builder.Configuration.GetConnectionString(connectionName);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                return builder;
            }

            builder.AddRedisDistributedCache(
                connectionName,
                settings => settings.DisableHealthChecks = true,
                options => RedisTimeoutDefaults.Apply(options, connectionString));
            builder.AddRedisClient(
                connectionName,
                settings => settings.DisableHealthChecks = true,
                options => RedisTimeoutDefaults.Apply(options, connectionString));

            return builder;
        }

        /// <summary>
        /// Backs the ASP.NET Core output cache with the same Redis instance when the named connection
        /// string is configured, so tag eviction crosses replicas instead of reaching only the replica
        /// that served the mutation.
        /// <para>
        /// A no-op when the connection string is absent: the built-in per-replica memory store still
        /// applies, which is correct at a single replica. Call this BEFORE <c>AddOutputCache(...)</c>;
        /// that call registers its store with <c>TryAdd</c>, so the explicit Redis store registered
        /// here wins either way, but keeping the order explicit documents the intent.
        /// </para>
        /// <para>
        /// The store opens no connection of its own: it rides the host's <c>IConnectionMultiplexer</c>
        /// (the client <c>AddRedisCaching</c> registers), so a replica holds one Redis connection rather
        /// than two, and a Redis configurator that reaches the client reaches the store with it. Call
        /// <c>AddRedisCaching</c> first, as <c>AddMmcaServiceHost</c> does; when no client is
        /// registered yet this call registers it for <paramref name="connectionName"/>, with the
        /// Aspire health check disabled.
        /// </para>
        /// <para>
        /// This integration registers no health check of its own, so there is nothing to disable here.
        /// The PING check contributed by <c>AddInfrastructureHealthChecks()</c> already covers
        /// reachability for the whole Redis resource.
        /// </para>
        /// </summary>
        /// <param name="connectionName">
        /// The connection-string name of the Redis resource. Defaults to
        /// <see cref="DefaultConnectionName"/>.
        /// </param>
        /// <returns>The same builder instance for chaining.</returns>
        public TBuilder AddRedisOutputCaching(string connectionName = DefaultConnectionName)
        {
            var connectionString = builder.Configuration.GetConnectionString(connectionName);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                return builder;
            }

            if (!HasRedisClient(builder.Services))
            {
                builder.AddRedisClient(
                    connectionName,
                    settings => settings.DisableHealthChecks = true,
                    options => RedisTimeoutDefaults.Apply(options, connectionString));
            }

            builder.Services.AddStackExchangeRedisOutputCache(static _ => { });
            builder.Services.AddOptions<RedisOutputCacheOptions>()
                .Configure<IServiceProvider>(static (options, services) =>
                    options.ConnectionMultiplexerFactory = () =>
                        Task.FromResult(services.GetRequiredService<IConnectionMultiplexer>()));

            return builder;
        }
    }

    /// <summary>Whether an unkeyed <see cref="IConnectionMultiplexer"/> is already registered.</summary>
    /// <param name="services">The host's service collection.</param>
    /// <returns><see langword="true"/> when a Redis client registration exists.</returns>
    private static bool HasRedisClient(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(IConnectionMultiplexer) && !descriptor.IsKeyedService)
            {
                return true;
            }
        }

        return false;
    }
}
