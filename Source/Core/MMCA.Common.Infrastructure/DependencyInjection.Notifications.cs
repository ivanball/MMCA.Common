using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.StackExchangeRedis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Application.Notifications;
using MMCA.Common.Infrastructure.Caching;
using MMCA.Common.Infrastructure.Configuration;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Notifications.Live;
using MMCA.Common.Infrastructure.Notifications.Push;
using MMCA.Common.Redis;
using StackExchange.Redis;

namespace MMCA.Common.Infrastructure;

public static partial class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the Notification module's EF Core entity configurations (PushNotification, UserNotification)
        /// so they are discovered during model creation, binds <see cref="NotificationSettings"/> from the
        /// <c>Notifications</c> section, and registers the retention sweep unless
        /// <c>Notifications:RetentionEnabled</c> is false.
        /// </summary>
        /// <param name="configuration">Application configuration the notification settings are bound from.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddNotificationInfrastructure(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            services.AddEntityConfigurationAssembly(
                typeof(Persistence.Configuration.EntityTypeConfiguration.Notifications.PushNotificationConfiguration).Assembly);

            var section = configuration.GetSection(NotificationSettings.SectionName);
            services.AddOptions<NotificationSettings>()
                .Bind(section)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // Gated on the switch read at registration, as the refresh-session sweep is; the service
            // checks it again when it starts. AddHostedService is a TryAddEnumerable, so a second call
            // adds no second sweep.
            if ((section.Get<NotificationSettings>() ?? new NotificationSettings()).RetentionEnabled)
            {
                services.AddHostedService<Notifications.NotificationCleanupService>();
            }

            return services;
        }

        /// <summary>
        /// Registers SignalR push notification services, replacing the default <see cref="NullPushNotificationSender"/>
        /// with <see cref="SignalRPushNotificationSender"/> and the default <see cref="NullLiveChannelPublisher"/>
        /// with <see cref="SignalRLiveChannelPublisher"/>. Optionally configures a Redis backplane when a Redis
        /// connection string is available. Logs one startup Warning when no
        /// <see cref="IChannelJoinAuthorizer"/> is registered.
        /// </summary>
        /// <param name="configuration">Application configuration for binding settings and detecting Redis.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddPushNotifications(IConfiguration configuration)
        {
            services.AddOptions<PushNotificationSettings>()
                .Bind(configuration.GetSection(PushNotificationSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            var signalRBuilder = services.AddSignalR();

            var redisConnectionString = configuration.GetConnectionString("redis");
            if (!string.IsNullOrEmpty(redisConnectionString))
            {
                // SECURITY (SEC-Common-53): the backplane channel name derives from the HUB TYPE, and
                // NotificationHub ships in this framework, so every consumer application computes the
                // identical channel on a shared Redis. Without a prefix a user-targeted push or a
                // live-channel event published by one application would be delivered to another
                // application's clients holding the same numeric user id. The prefix is per
                // application by default and needs no configuration.
                var channelPrefix = ApplicationNamespace.Resolve(configuration, environment: null);
                signalRBuilder.AddStackExchangeRedis(redisConnectionString, options =>
                {
                    RedisTimeoutDefaults.Apply(options.Configuration, redisConnectionString);
                    options.Configuration.ChannelPrefix = RedisChannel.Literal(channelPrefix);
                });

                // Every registered IRedisConfigurationOptionsConfigurator runs on the backplane's
                // options before it connects, after the framework's timeouts.
                services.AddOptions<RedisOptions>()
                    .PostConfigure<IEnumerable<IRedisConfigurationOptionsConfigurator>>(static (options, configurators) =>
                    {
                        foreach (var configurator in configurators)
                        {
                            configurator.Configure(options.Configuration);
                        }
                    });
            }

            // Replace the default Null implementations with the SignalR-backed ones.
            services.AddTransient<IPushNotificationSender, SignalRPushNotificationSender>();
            services.AddTransient<ILiveChannelPublisher, SignalRLiveChannelPublisher>();
            // Replace, not TryAdd: AddSignalR above already registered SignalR's DefaultUserIdProvider
            // (NameIdentifier only), so a TryAdd here would never take effect and a principal carrying
            // only the raw sub claim would get a null UserIdentifier.
            services.Replace(ServiceDescriptor.Singleton<IUserIdProvider, ClaimBasedUserIdProvider>());

            // Channel joins are refused without an IChannelJoinAuthorizer; one startup Warning names
            // the interface when none is registered. AddHostedService is a TryAddEnumerable, so a
            // second call adds no second warning.
            services.AddHostedService<Notifications.ChannelJoinAuthorizerMissingWarningService>();

            return services;
        }
    }
}
