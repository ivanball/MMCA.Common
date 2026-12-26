using Microsoft.AspNetCore.OutputCaching.StackExchangeRedis;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Infrastructure.Caching;
using MMCA.Common.Infrastructure.Concurrency;
using MMCA.Common.Infrastructure.Redis;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure;

public static partial class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the in-process cache service (<see cref="MemoryCacheService"/>), the cache of a
        /// host with no distributed L2. A host that registers one (Redis via <c>AddRedisCaching()</c>)
        /// also calls <see cref="AddCommonHybridCache"/>, which replaces this registration with the
        /// two-level cache; resolving <see cref="ICacheService"/> with a distributed cache registered
        /// and no such call throws, naming the call.
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddCaching(IConfiguration? configuration = null)
        {
            services.AddMemoryCache();

            // Optional key namespace so services sharing one cache instance cannot collide
            // (Cache:KeyPrefix). Absent configuration, the shared stores fall back to the per-application
            // namespace (CacheKeyNamespace.From, SEC-Common-53).
            //
            // The same Cache section also carries the TTL policy (CacheSettings) and the one knob the
            // Application-layer query pipeline needs (QueryCachePipelineSettings, defined there
            // because that layer cannot reference this assembly; Infrastructure binds it here so both
            // views read the same keys). Both are registered even without configuration, so
            // IOptions<T> always resolves to the framework defaults rather than failing a host that
            // calls the parameterless overload.
            if (configuration is not null)
            {
                // A non-empty prefix must end in ':' (it is concatenated verbatim, so "adc" would
                // yield keys like "adchc:..."), checked at startup like the rest of the section.
                services.AddOptions<CacheKeyPrefixOptions>()
                    .Bind(configuration.GetSection(CacheKeyPrefixOptions.SectionName))
                    .ValidateOnStart();
                services.TryAddEnumerable(
                    ServiceDescriptor.Singleton<IValidateOptions<CacheKeyPrefixOptions>, CacheKeyPrefixOptionsValidator>());

                services.AddOptions<CacheSettings>()
                    .Bind(configuration.GetSection(CacheSettings.SectionName))
                    .ValidateDataAnnotations()
                    .ValidateOnStart();

                services.AddOptions<Application.Settings.QueryCachePipelineSettings>()
                    .Bind(configuration.GetSection(Application.Settings.QueryCachePipelineSettings.SectionName))
                    .ValidateDataAnnotations()
                    .ValidateOnStart();
            }
            else
            {
                services.AddOptions<CacheSettings>();
                services.AddOptions<Application.Settings.QueryCachePipelineSettings>();
            }

            // The Redis output-cache store (MMCA.Common.Aspire AddRedisOutputCaching) takes the same
            // namespace as the cache and lock keys, so two applications on one Redis do not share
            // output-cache entries or tag sets (SEC-Common-53, ADR-135). InstanceName is safe here,
            // unlike for IDistributedCache: the store prefixes its value AND tag keys itself, so tag
            // eviction sees the same key shape. PostConfigure runs after the store's own Configure,
            // and an InstanceName a host set explicitly is kept. Inert when no store is registered.
            services.AddOptions<RedisOutputCacheOptions>()
                .PostConfigure<IServiceProvider>((options, sp) =>
                {
                    if (string.IsNullOrEmpty(options.InstanceName))
                    {
                        options.InstanceName = CacheKeyNamespace.From(sp).Prefix;
                    }
                });

            services.TryAddSingleton<ICacheService>(sp =>
            {
                // A shared distributed cache is served by the two-level cache only
                // (AddCommonHybridCache, which replaces this registration). Reaching this factory
                // with one registered means the host wired Redis without that call; falling back to
                // the in-process cache would silently make single-use records and the lockout
                // flag per-replica, so fail loudly and name the call instead.
                var distributedCache = sp.GetService<IDistributedCache>();
                if (distributedCache is not null and not MemoryDistributedCache)
                {
                    throw new InvalidOperationException(
                        $"A distributed cache ({distributedCache.GetType().Name}) is registered, but the cache service over it is not. " +
                        "Call services.AddCommonHybridCache() (or AddCommonHybridCacheWhenRedisConfigured(configuration), " +
                        "paired with AddRedisCaching()) so ICacheService uses the shared store.");
                }

                // In-process: the keyspace is private to this process, so no prefix is needed. The
                // store owns a size-limited cache instance (Cache:MemoryEntryLimit) rather than the
                // shared IMemoryCache, whose other writers set no entry size and would throw under a
                // limit; the container disposes the store and the store its instance.
                return MemoryCacheService.CreateOwned(sp.GetService<IOptions<CacheSettings>>());
            });

            // Decides on the store when it is resolved, so it is right whether or not
            // AddCommonHybridCache runs, before or after this call.
            services.TryAddSingleton<ICrossServiceKeyProbe>(CrossServiceKeyProbe.From);

            // Cross-replica mutual exclusion, registered alongside the cache because five
            // in-framework callers pair the two: the API idempotency filter guards its execute-then-store
            // window, password-reset token redemption guards its read, compare and remove of one cache
            // record, the two-factor authenticator guards its read, compare and write of an account's
            // last accepted time step, OAuthControllerBase guards its
            // read-and-burn of a single-use exchange code, and PasskeyChallenges guards each challenge
            // redemption and each account's passkey deletes. Other callers take it without the cache:
            // PermissionRoleEditUnit and the periodic cleanup services' cycle lock (outbox,
            // internal-command, refresh-session, notification and PostgreSQL dead-letter cleanup).
            // Redis when a multiplexer is
            // registered, process-local (and warn-once) otherwise, mirroring the cache above.
            services.TryAddSingleton<IDistributedLock>(sp =>
            {
                var multiplexer = sp.GetService<IConnectionMultiplexer>();
                if (multiplexer is not null)
                {
                    var redisLogger = sp.GetService<ILogger<RedisDistributedLock>>()
                        ?? NullLogger<RedisDistributedLock>.Instance;
                    var keyNamespace = CacheKeyNamespace.From(sp);
                    return new RedisDistributedLock(multiplexer, redisLogger, keyNamespace, sp.GetService<TimeProvider>());
                }

                var fallbackLogger = sp.GetService<ILogger<InProcessDistributedLock>>()
                    ?? NullLogger<InProcessDistributedLock>.Instance;
                return new InProcessDistributedLock(fallbackLogger);
            });

            // Atomic fixed-window counters (rate limits, brute-force throttles), chosen exactly as the
            // lock above: Redis when a multiplexer is registered, so every replica counts against one
            // number, and process-local otherwise.
            services.TryAddSingleton<ICounterStore>(sp =>
            {
                var timeProvider = sp.GetService<TimeProvider>();
                var multiplexer = sp.GetService<IConnectionMultiplexer>();
                if (multiplexer is not null)
                {
                    var counterLogger = sp.GetService<ILogger<RedisCounterStore>>()
                        ?? NullLogger<RedisCounterStore>.Instance;
                    return new RedisCounterStore(multiplexer, counterLogger, CacheKeyNamespace.From(sp), timeProvider);
                }

                return new InMemoryCounterStore(timeProvider);
            });

            return services;
        }

        /// <summary>
        /// Replaces the registered <see cref="ICacheService"/> with the two-level
        /// <see cref="HybridCache"/> implementation: an in-process L1 in front of the host's
        /// distributed cache.
        /// </summary>
        /// <param name="configure">Optional hook to adjust the <see cref="HybridCacheOptions"/> after the framework defaults are applied.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// <para>
        /// Required for, and intended for, hosts that register a distributed L2 (Redis): it is the
        /// only cache service over a shared store. A memory-only host gains nothing:
        /// <see cref="MemoryCacheService"/> is already in-process.
        /// </para>
        /// <para>
        /// <b>Throws when no shared distributed cache is registered yet.</b> Without a real L2 the
        /// two-level cache stores nothing on the shared-store path (single-use records and the reads
        /// that bypass L1 would always miss), so a call with no distributed cache registered, or with
        /// only the in-memory <c>MemoryDistributedCache</c>, fails here naming the missing Redis
        /// configuration. Register the L2 first (<c>AddRedisCaching()</c>, MMCA.Common.Aspire), or call
        /// <see cref="AddCommonHybridCacheWhenRedisConfigured"/>, which skips this call when Redis is
        /// not configured.
        /// </para>
        /// <para>
        /// Order-independent with <c>AddInfrastructure</c> and
        /// <c>AddCaching</c>, in both directions. Called first, this
        /// registration is already present when <c>AddCaching</c>'s <c>TryAddSingleton</c> runs, so
        /// that one no-ops; called second, <c>RemoveAll</c> drops what <c>AddCaching</c> registered
        /// before adding this one. Either way the host ends with exactly one
        /// <see cref="ICacheService"/> and it is this one.
        /// </para>
        /// <para>
        /// <b>That includes a host's own custom <see cref="ICacheService"/>:</b> <c>RemoveAll</c> does
        /// not distinguish the framework's registration from anyone else's. Calling this is a
        /// statement that the two-level cache is the cache, so a host with a bespoke implementation
        /// should not call it.
        /// </para>
        /// <para>
        /// Cache keys are namespaced by the <c>Cache:KeyPrefix</c> section. The optional
        /// <see cref="IConnectionMultiplexer"/> holds the generation tokens prefix invalidation
        /// replaces, so an invalidation reaches every replica; without it the tokens, and therefore
        /// the invalidation, stay in this process.
        /// </para>
        /// </remarks>
        /// <exception cref="InvalidOperationException">No shared distributed cache is registered.</exception>
        public IServiceCollection AddCommonHybridCache(Action<HybridCacheOptions>? configure = null)
        {
            EnsureSharedDistributedCacheRegistered(services);

            services.AddHybridCache();

            // The library reads this cache instead of the registered one, so an outage of the host's
            // Redis connection costs one client timeout per window and not one per read. Keyed, so
            // every other consumer of IDistributedCache keeps the store as the host registered it.
            services.TryAddKeyedSingleton<IDistributedCache>(OutageAwareDistributedCache.ServiceKey, static (sp, _) =>
            {
                var registered = sp.GetRequiredService<IDistributedCache>();
                return sp.GetService<IConnectionMultiplexer>() is { } connection
                    ? OutageAwareDistributedCache.Wrap(registered, new RedisOutageGuard(connection, sp.GetService<TimeProvider>()))
                    : registered;
            });

            // Configured through the options pipeline rather than the AddHybridCache callback,
            // because the TTL policy now comes from the bound Cache section and the callback has no
            // service provider to read it from. The host's own hook still runs last, so it can
            // override anything the framework set.
            services.AddOptions<HybridCacheOptions>()
                .Configure<IOptions<CacheSettings>>((options, cacheSettings) =>
                {
                    // Same TTL policy the rest of the framework applies, expressed in HybridCache's
                    // own option type; the local copy is capped so a replica that misses an
                    // invalidation re-reads L2 within the window.
                    var settings = cacheSettings.Value;
                    options.DefaultEntryOptions = new HybridCacheEntryOptions
                    {
                        Expiration = settings.DefaultDuration,
                        LocalCacheExpiration = settings.LocalCacheDuration ?? HybridCacheService.LocalCacheDefault,
                    };

                    options.DistributedCacheServiceKey ??= OutageAwareDistributedCache.ServiceKey;

                    configure?.Invoke(options);
                });

            // Deliberately RemoveAll + Add rather than TryAdd: this call is the host stating which
            // cache wins, and it has to win whether it runs before or after AddInfrastructure.
            services.RemoveAll<ICacheService>();
            services.AddSingleton<ICacheService>(sp =>
            {
                var logger = sp.GetService<ILogger<HybridCacheService>>()
                    ?? NullLogger<HybridCacheService>.Instance;
                var multiplexer = sp.GetService<IConnectionMultiplexer>();
                var keyNamespace = CacheKeyNamespace.From(sp);

                // Cross-service keys (the soft-deleted-user and view-as ended markers) get the namespace every service of
                // the deployment shares, so Identity's write is the entry every other service reads.
                return new HybridCacheService(
                    sp.GetRequiredService<HybridCache>(),
                    logger,
                    multiplexer,
                    keyNamespace,
                    sp.GetService<IOptions<CacheSettings>>(),
                    CacheKeyNamespace.CrossServiceFrom(sp),
                    sp.GetService<TimeProvider>());
            });

            return services;
        }

        /// <summary>
        /// Calls <see cref="AddCommonHybridCache"/> only when the Redis connection string is
        /// configured, and otherwise leaves the host's cache registration untouched.
        /// </summary>
        /// <remarks>
        /// <see cref="AddCommonHybridCache"/> throws when no shared distributed cache is registered;
        /// this overload is the conditional form for a host where Redis is optional, leaving the
        /// <see cref="MemoryCacheService"/> fallback in place when it is not configured. Pair it with
        /// <c>AddRedisCaching()</c> (MMCA.Common.Aspire), called BEFORE this one, which registers the
        /// distributed cache and the <see cref="IConnectionMultiplexer"/> the hybrid tier keeps its
        /// invalidation tokens on, under the same connection name. Order-independent with
        /// <c>AddInfrastructure</c>, as <see cref="AddCommonHybridCache"/> is.
        /// </remarks>
        /// <param name="configuration">The host configuration holding the connection string.</param>
        /// <param name="connectionName">The connection-string name of the Redis resource. Defaults to <c>redis</c>, the name every MMCA host uses.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddCommonHybridCacheWhenRedisConfigured(
            IConfiguration configuration,
            string connectionName = "redis")
        {
            ArgumentNullException.ThrowIfNull(configuration);

            if (!string.IsNullOrWhiteSpace(configuration.GetConnectionString(connectionName)))
            {
                services.AddCommonHybridCache();
            }

            return services;
        }

        /// <summary>
        /// Registers a configurator for the StackExchange.Redis <see cref="ConfigurationOptions"/> of
        /// every Redis connection the framework opens (the Redis client and distributed cache, the
        /// output-cache store, the SignalR backplane and the PING health check's own connection), run
        /// on each connection's options before it connects. Adapter packages call this from their own
        /// registration method (for example <c>AddAzureRedisEntraAuthentication(configuration)</c>); a
        /// host calls it directly only for a configurator of its own. Order-independent relative to
        /// <c>AddInfrastructure</c>, <c>AddPushNotifications</c> and the <c>AddRedis*</c> calls, since
        /// every connection point reads the configurators when it first connects. Idempotent per
        /// configurator type.
        /// </summary>
        /// <param name="configurator">The configurator instance.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddRedisConfigurationOptionsConfigurator(IRedisConfigurationOptionsConfigurator configurator)
        {
            ArgumentNullException.ThrowIfNull(configurator);

            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRedisConfigurationOptionsConfigurator>(configurator));

            // The bridge MMCA.Common.Aspire reaches the configurators through (see the type remarks).
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IPostConfigureOptions<ConfigurationOptions>, RedisConfigurationOptionsPostConfigure>());

            return services;
        }
    }

    /// <summary>
    /// Fails <c>AddCommonHybridCache</c> when the collection holds no shared distributed cache: none
    /// at all, or the in-memory <see cref="MemoryDistributedCache"/> as the one that would resolve.
    /// A factory registration is trusted, since its type is unknown until it runs.
    /// </summary>
    /// <param name="services">The collection being configured.</param>
    /// <exception cref="InvalidOperationException">No shared distributed cache is registered.</exception>
    private static void EnsureSharedDistributedCacheRegistered(IServiceCollection services)
    {
        // The last non-keyed registration is the one IDistributedCache resolves to.
        var registered = services.LastOrDefault(d => d.ServiceType == typeof(IDistributedCache) && !d.IsKeyedService);

        var isInMemory = registered is not null
            && (registered.ImplementationType == typeof(MemoryDistributedCache)
                || registered.ImplementationInstance is MemoryDistributedCache);

        if (registered is null || isInMemory)
        {
            throw new InvalidOperationException(
                "AddCommonHybridCache needs a shared distributed cache (Redis) registered before it, and "
                + (registered is null ? "none is" : "only the in-memory MemoryDistributedCache is")
                + ". Configure the 'ConnectionStrings:redis' connection string and call builder.AddRedisCaching() first, "
                + "or call AddCommonHybridCacheWhenRedisConfigured(configuration), which keeps the in-process cache when Redis is not configured.");
        }
    }
}
