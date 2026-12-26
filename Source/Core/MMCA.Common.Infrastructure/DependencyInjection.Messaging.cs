using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Messaging;
using MMCA.Common.Infrastructure.Configuration;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Messaging.Broker;
using MMCA.Common.Infrastructure.Messaging.Consumers;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Messaging.Transports;
using MMCA.Common.Infrastructure.Messaging.Transports.PostgreSql;
using MMCA.Common.Infrastructure.Messaging.Transports.RabbitMq;

namespace MMCA.Common.Infrastructure;

public static partial class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Replaces the default in-process <see cref="IMessageBus"/> registration with the
        /// broker-backed <see cref="BrokerMessageBus"/> and wires the host's receive side. Call this
        /// from a microservice host's <c>Program.cs</c> AFTER <c>AddInfrastructure(configuration)</c>.
        /// <para>
        /// The transport is selected by <see cref="MessageBusSettings.Provider"/>:
        /// <list type="bullet">
        ///   <item><see cref="MessageBusProviders.RabbitMq"/>: built in; local dev (Aspire RabbitMQ container).</item>
        ///   <item><see cref="MessageBusProviders.PostgreSql"/>: built in; topics, queues and redeliveries
        ///   in tables of any PostgreSQL database.</item>
        ///   <item><see cref="MessageBusProviders.InProcess"/>: no-op; this method returns without
        ///   modifying the container, leaving the default <see cref="InProcessMessageBus"/> in place.</item>
        ///   <item>Any other name: the <see cref="IBrokerTransport"/> an adapter package registered
        ///   under it: <c>AzureServiceBus</c> through <c>AddAzureServiceBusTransport()</c> from
        ///   <c>MMCA.Common.Azure</c>, or <c>AmazonSqs</c> through <c>AddAmazonSqsTransport()</c> from
        ///   <c>MMCA.Common.Aws</c>. The adapter call must come BEFORE this one; a name with no
        ///   registered transport throws here, naming the package and the call.</item>
        /// </list>
        /// </para>
        /// <para>
        /// Everything that is the same on every broker is registered here, once: the host's
        /// <see cref="BrokerTopology"/> (one queue, <c>MessageBus:QueueName</c> or the application name,
        /// with one subscription per consumed event), the scoped consumers, the
        /// <see cref="IBrokerReceivePipeline"/> (trace context, origin restore, inbox, retry,
        /// redelivery and dead-letter decisions) and the outbox-only publish path. The transport then
        /// registers only its <see cref="IBrokerPublisher"/> and its hosted receiver.
        /// </para>
        /// <para>
        /// A broker host must configure <c>Application:Namespace</c>, with the same value on every service
        /// of the application: it prefixes every topic, so services that resolved different namespaces
        /// would never exchange an event. Without it this method throws.
        /// </para>
        /// <para>
        /// Consumer registration is the responsibility of each service: pass an action that calls
        /// <c>RegisterIntegrationEventConsumer&lt;TEvent&gt;()</c> (or
        /// <c>RegisterUpcastedIntegrationEventConsumer&lt;TEvent&gt;()</c> for a retired contract) for
        /// every integration event the service handles.
        /// </para>
        /// </summary>
        /// <param name="configuration">Application configuration providing the <c>MessageBus</c> section.</param>
        /// <param name="configureConsumers">Optional callback declaring the integration events this host consumes.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddBrokerMessaging(
            IConfiguration configuration,
            Action<IBrokerConsumerBuilder>? configureConsumers = null)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            var settings = configuration.GetSection(MessageBusSettings.SectionName).Get<MessageBusSettings>()
                ?? new MessageBusSettings();

            if (MessageBusProviders.IsInProcess(settings.Provider))
            {
                return services;
            }

            // Checked here as well as in AddInfrastructure: a service host that wires the broker
            // without the full infrastructure registration must still fail loudly rather than run a
            // broker bus whose only delivery channel was turned off.
            EnsureOutboxAvailableForProvider(settings);

            // Resolved before anything is registered, so an unregistered provider fails without
            // leaving a half-registered broker behind.
            var transport = ResolveBrokerTransport(services, settings.Provider);

            // SECURITY (SEC-Common-53): every topic is prefixed with the application namespace, so two
            // applications sharing one broker never publish onto each other's topics. It must be set
            // explicitly: the fallback (the host's own application name) differs per service.
            EnsureApplicationNamespaceConfigured(configuration, settings);
            var applicationNamespace = ApplicationNamespace.Resolve(configuration, environment: null);
            var builder = new BrokerConsumerBuilder(applicationNamespace);
            configureConsumers?.Invoke(builder);

            var topology = new BrokerTopology(
                applicationNamespace,
                BrokerNaming.Queue(settings.QueueName, configuration["applicationName"]),
                [.. builder.Subscriptions]);

            services.AddSingleton(topology);

            // Origin signing (STRIDE-S-001/T-001): the bus signs, the pipeline verifies, and a host
            // without a key gets one startup Warning outside Development.
            services.AddOriginSigning(configuration);
            services.AddOriginSigningNotice();

            // The receiver asks it before it takes its first message.
            AddBackgroundWorkHold(services, configuration);

            // One scoped consumer per subscription, resolved by the receive pipeline from the fresh
            // scope of each attempt.
            foreach (var subscription in topology.Subscriptions)
            {
                services.TryAddScoped(BrokerConsumerBuilder.ConsumerTypeFor(subscription));
            }

            var maxRedeliveryDelay = transport.MaxRedeliveryDelay;

            // The inbox's dedup horizon, read from configuration like the MessageBus section above so
            // a host that wires the broker without AddInfrastructure still honours it. No inbox, no
            // horizon: with nothing to dedupe against, age adds nothing.
            var inboxHorizon = new Persistence.Inbox.InboxPosture(
                settings,
                configuration.GetSection(Persistence.Inbox.InboxSettings.SectionName).Get<Persistence.Inbox.InboxSettings>()
                    ?? new Persistence.Inbox.InboxSettings()).Horizon;
            services.TryAddSingleton<IBrokerReceivePipeline>(sp => new BrokerReceivePipeline(
                sp.GetRequiredService<BrokerTopology>(),
                sp.GetRequiredService<IServiceScopeFactory>(),
                settings,
                maxRedeliveryDelay,
                sp.GetService<TimeProvider>() ?? TimeProvider.System,
                sp.GetRequiredService<ILogger<BrokerReceivePipeline>>(),
                inboxHorizon)
            {
                OriginSigner = sp.GetService<OriginSigner>(),
            });

            // Swap the default in-process bus for the broker-backed one. Use Replace so we
            // overwrite the AddServices() registration rather than appending a second one.
            services.Replace(ServiceDescriptor.Scoped<IMessageBus>(sp => new BrokerMessageBus(
                sp.GetRequiredService<IBrokerPublisher>(),
                sp.GetRequiredService<BrokerTopology>(),
                sp.GetService<ICurrentUserService>(),
                sp.GetService<ITenantContext>(),
                sp.GetService<ICorrelationContext>())
            {
                OriginSigner = sp.GetService<OriginSigner>(),
            }));

            // Also replace IEventBus so application code that publishes integration events
            // (via IEventBus.PublishAsync) writes to the outbox
            // and signals the OutboxProcessor, but does NOT dispatch in-process. The
            // OutboxProcessor's broker-publish path becomes the only delivery channel.
            services.Replace(ServiceDescriptor.Scoped<IEventBus, BrokerEventBus>());

            // Consumer-side idempotency. This branch only runs for a broker transport (the
            // in-process provider returned above), and MessageBusSettings.IsInboxEnabled resolves
            // unset to ON for a broker: at-least-once delivery without dedup is not a default worth
            // shipping. A host that has not migrated the InboxMessages table opts out explicitly
            // with MessageBus:EnableInbox=false and gets the startup Warning below.
            if (settings.IsInboxEnabled)
            {
                services.TryAddScoped<Persistence.Inbox.IInboxStore, Persistence.Inbox.EfInboxStore>();

                // The atomic half of the per-handler inbox (ADR-021): ScopedIntegrationEventHandlerBase
                // resolves it from the scope it opens per delivery and stages the handler's row there,
                // so the handler's own save commits it. Not registered when the inbox is off, which
                // is how the base knows to stage nothing.
                services.TryAddScoped<Application.Interfaces.Events.IInboxRecorder, Persistence.Inbox.EfInboxRecorder>();

                // The store stamps ProcessedOn from the injected clock. AddServices registers it
                // too; TryAdd keeps this call self-sufficient without displacing a host's own clock.
                services.TryAddSingleton(TimeProvider.System);
            }
            else
            {
                services.TryAddSingleton<Persistence.Inbox.IInboxStore, Persistence.Inbox.NoOpInboxStore>();

                // Loudly off: a disabled dedup store looks exactly like an enabled one until a
                // duplicate side effect reaches a customer. One startup Warning makes the posture
                // visible for the cost of a single log line.
                services.AddHostedService<Persistence.Inbox.InboxDisabledWarningService>();
            }

            // Last, so the transport sees every framework registration above (the topology and the
            // pipeline its receiver resolves). Configuration errors throw here, at startup.
            transport.Register(
                services,
                new BrokerTransportContext(
                    settings,
                    ResolveBrokerConnectionString(configuration, settings),
                    configuration,
                    topology));

            return services;
        }

        /// <summary>
        /// Registers a broker transport that <see cref="AddBrokerMessaging"/> can select by name
        /// through <c>MessageBus:Provider</c>. Adapter packages call this from their own registration
        /// method (for example <c>AddAzureServiceBusTransport()</c>); a host calls it directly only
        /// for a transport of its own. Must run BEFORE <see cref="AddBrokerMessaging"/>, which picks
        /// the transport while it registers the broker services. Idempotent per transport type, so
        /// registering the same adapter twice is harmless; when two transports share a name, the last
        /// one registered wins.
        /// </summary>
        /// <param name="transport">The transport instance.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddBrokerTransport(IBrokerTransport transport)
        {
            ArgumentNullException.ThrowIfNull(transport);

            if (string.IsNullOrWhiteSpace(transport.Name))
            {
                throw new ArgumentException("A broker transport must have a non-empty Name.", nameof(transport));
            }

            services.TryAddEnumerable(ServiceDescriptor.Singleton<IBrokerTransport>(transport));

            return services;
        }
    }

    /// <summary>
    /// Picks the transport for a broker provider: the built-in RabbitMQ or PostgreSQL transport, else the LAST
    /// adapter transport registered under that name (instances only, read straight off the
    /// collection because the choice has to be made while the broker services are being registered,
    /// before any provider exists).
    /// </summary>
    /// <param name="services">The service collection being configured.</param>
    /// <param name="provider">The configured <c>MessageBus:Provider</c>.</param>
    /// <returns>The transport to register.</returns>
    /// <exception cref="InvalidOperationException">No transport is registered under <paramref name="provider"/>.</exception>
    private static IBrokerTransport ResolveBrokerTransport(IServiceCollection services, string provider)
    {
        if (MessageBusProviders.IsRabbitMq(provider))
        {
            return new RabbitMqBrokerTransport();
        }

        if (MessageBusProviders.IsPostgreSql(provider))
        {
            return new PostgreSqlBrokerTransport();
        }

        var registered = services
            .Where(descriptor => descriptor.ServiceType == typeof(IBrokerTransport) && !descriptor.IsKeyedService)
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<IBrokerTransport>()
            .ToList();

        var match = registered.LastOrDefault(t => string.Equals(t.Name, provider, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match;
        }

        var available = string.Join(
            ", ",
            new[] { MessageBusProviders.InProcess, MessageBusProviders.RabbitMq, MessageBusProviders.PostgreSql }.Concat(registered.Select(t => t.Name)));
        var remedy = MessageBusProviders.KnownAdapterTransports.TryGetValue(provider, out var adapter)
            ? $"Reference the {adapter.Package} package and call {adapter.Registration} BEFORE AddBrokerMessaging(...)."
            : $"Register an IBrokerTransport named '{provider}' with services.AddBrokerTransport(...) BEFORE AddBrokerMessaging(...), or correct the provider name.";

        throw new InvalidOperationException(
            $"MessageBus:Provider is '{provider}', but no broker transport by that name is registered. {remedy} Available providers: {available}.");
    }

    /// <summary>
    /// Fails the registration when a broker transport is paired with an explicitly disabled outbox.
    /// The outbox is the ONLY publish path a broker deployment has: <c>BrokerEventBus</c> writes rows
    /// and signals, and <c>OutboxProcessor</c> is what turns them into broker messages. Without the
    /// processor every published integration event would accumulate unsent (or, with the rows also
    /// skipped, vanish), which looks exactly like a healthy service until a downstream consumer is
    /// found to have received nothing for hours. Throwing here makes it a startup failure the first
    /// time the host runs instead of a silent loss of every cross-service event.
    /// </summary>
    /// <param name="settings">The resolved message bus settings.</param>
    /// <exception cref="InvalidOperationException">
    /// A broker transport is configured and <c>MessageBus:EnableOutbox</c> is explicitly
    /// <see langword="false"/>.
    /// </exception>
    private static void EnsureOutboxAvailableForProvider(MessageBusSettings settings)
    {
        if (!MessageBusProviders.IsInProcess(settings.Provider) && settings.EnableOutbox == false)
        {
            throw new InvalidOperationException(
                $"MessageBus:EnableOutbox=false is not supported with the '{settings.Provider}' transport. A broker deployment publishes integration events exclusively through the outbox (BrokerEventBus writes the rows, OutboxProcessor publishes them), so disabling it drops every cross-service event silently. Remove MessageBus:EnableOutbox (or set it to true) for a broker transport; the setting exists to let a single-process host opt out of store-and-forward.");
        }
    }

    /// <summary>
    /// Fails the registration when a broker transport is selected and <c>Application:Namespace</c> is
    /// not configured. Every topic is prefixed with the application namespace, and without an explicit
    /// value <see cref="ApplicationNamespace.Resolve"/> falls back to the host's own application name,
    /// which is different in every service of a multi-service application: each service would then
    /// publish and subscribe on topics of its own, and every cross-service event would be lost
    /// without an error anywhere. Throwing here turns that into a startup failure.
    /// </summary>
    /// <param name="configuration">The application configuration.</param>
    /// <param name="settings">The resolved message bus settings.</param>
    /// <exception cref="InvalidOperationException">
    /// A broker transport is configured and <c>Application:Namespace</c> is missing or blank.
    /// </exception>
    private static void EnsureApplicationNamespaceConfigured(IConfiguration configuration, MessageBusSettings settings)
    {
        if (string.IsNullOrWhiteSpace(configuration[ApplicationNamespace.ConfigurationKey]))
        {
            throw new InvalidOperationException(
                $"MessageBus:Provider is '{settings.Provider}', but {ApplicationNamespace.ConfigurationKey} is not configured. "
                + "Every broker topic is prefixed with the application namespace, so every service of one application must share the same value: "
                + "without it each service falls back to its own application name, publishers and consumers end up on different topics, and integration events are silently lost. "
                + $"Set {ApplicationNamespace.ConfigurationKey} to the same value on every service of the application, for example \"Application\": {{ \"Namespace\": \"contoso-shop\" }} in appsettings.json "
                + "or the environment variable Application__Namespace=contoso-shop.");
        }
    }

    /// <summary>
    /// Resolves the broker connection string. Order of precedence:
    /// <list type="number">
    ///   <item><c>MessageBus:ConnectionString</c>: explicit override in appsettings/secrets.</item>
    ///   <item><c>ConnectionStrings:rabbitmq</c>: Aspire injects this via <c>WithReference(broker)</c>.</item>
    ///   <item><c>ConnectionStrings:messaging</c>: alternative Aspire convention.</item>
    /// </list>
    /// Without this fallback a transport would keep its own default host (RabbitMQ's
    /// <c>localhost:5672</c>) and fail to reach the Aspire-allocated broker container port.
    /// </summary>
    private static string? ResolveBrokerConnectionString(IConfiguration configuration, MessageBusSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ConnectionString))
        {
            return settings.ConnectionString;
        }

        return configuration.GetConnectionString("rabbitmq")
            ?? configuration.GetConnectionString("messaging");
    }
}
