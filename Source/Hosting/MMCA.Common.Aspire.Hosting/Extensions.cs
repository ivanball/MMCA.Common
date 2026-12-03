using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Dotnet;

namespace MMCA.Common.Aspire.Hosting;

/// <summary>
/// AppHost-side extensions used by extracted-microservice deployments to wire the
/// cross-cutting infrastructure (broker, JWKS-based identity discovery, message-bus
/// configuration) onto Aspire project resources.
/// <para>
/// These extensions live in a separate assembly from <c>MMCA.Common.Aspire</c> (which is
/// the service-defaults assembly consumed by every running service) so that running
/// services do not pull in the full <c>Aspire.Hosting</c> package and its dependencies.
/// </para>
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "False positive: with multiple extension(T) blocks in one static class, CA1708 flags the compiler-generated grouping members as case-colliding. No user-visible identifier differs only by case.")]
public static class Extensions
{
    /// <summary>
    /// Default Aspire resource name used for the RabbitMQ container.
    /// </summary>
    public const string DefaultBrokerResourceName = "rabbitmq";

    /// <summary>
    /// Registrations per IP per hour allowed while an E2E suite is running (see
    /// <c>WithE2eRegistrationThrottleLift</c>). High enough that no suite can reach it; production
    /// keeps the real anti-abuse throttle.
    /// </summary>
    public const int E2eRegistrationsPerIpPerHour = 1000;

    /// <summary>
    /// The environment variable an E2E workflow sets to ask for both E2E lifts (the Identity
    /// registration throttle and the gateway edge limiter). Absent locally and in production, which
    /// is what makes every lift a no-op there.
    /// </summary>
    internal const string E2eLiftTriggerVariable = "E2E_LIFT_REGISTRATION_THROTTLE";

    /// <summary>
    /// The environment variable an E2E workflow sets to pin the UI host to InteractiveServer (see
    /// <c>WithE2eForceServer</c>). Absent locally and in production.
    /// </summary>
    public const string E2eForceServerTriggerVariable = "E2E_FORCE_SERVER";

    /// <summary>
    /// The environment variable <c>WithE2eForceServer</c> writes onto the UI resource; the UI host
    /// reads it as the <c>E2E:ForceServer</c> configuration key.
    /// </summary>
    public const string E2eForceServerConfigurationKey = "E2E__ForceServer";

    /// <summary>
    /// The environment variable a local run sets to pin the UI host to InteractiveWebAssembly (see
    /// <c>WithE2eForceWebAssembly</c>). It also implies both E2E lifts and vetoes
    /// <c>WithE2eForceServer</c>, so a forced-WebAssembly run needs no second variable. Absent in CI
    /// and in production.
    /// </summary>
    public const string E2eForceWebAssemblyTriggerVariable = "E2E_FORCE_WASM";

    /// <summary>
    /// The environment variable <c>WithE2eForceWebAssembly</c> writes onto the UI resource; the UI host
    /// reads it as the <c>E2E:ForceWebAssembly</c> configuration key.
    /// </summary>
    public const string E2eForceWebAssemblyConfigurationKey = "E2E__ForceWebAssembly";

    /// <summary>
    /// Requests per window per client IP the gateway allows while an E2E suite is running (see
    /// <c>WithE2eGatewayRateLimitLift</c>). High enough that no suite can reach it.
    /// </summary>
    internal const int E2eGatewayPermitLimit = 100000;

    /// <summary>
    /// Concurrent requests in flight the gateway allows while an E2E suite is running (see
    /// <c>WithE2eGatewayRateLimitLift</c>).
    /// </summary>
    internal const int E2eGatewayGlobalConcurrencyLimit = 10000;

    /// <summary>
    /// Requests per window the tighter named auth policy allows while an E2E suite is running (see
    /// <c>WithE2eGatewayRateLimitLift</c>).
    /// </summary>
    internal const int E2eAuthTightPermitLimit = 100000;

    /// <summary>
    /// Requests per window per client IP the Identity service's auth-ip limiter allows while an E2E
    /// suite is running (see <c>WithE2eRegistrationThrottleLift</c>). High enough that no suite can
    /// reach it.
    /// </summary>
    internal const int E2eAuthIpPermitLimit = 100000;

    /// <summary>
    /// Configuration section a service's own rate limiter binds from. Mirrors
    /// <c>MMCA.Common.API</c>'s <c>RateLimitingSettings.SectionName</c> rather than referencing it,
    /// for the same reason as <see cref="GatewayRateLimitingSection"/>; a unit test cross-asserts the
    /// two are equal.
    /// </summary>
    internal const string RateLimitingSection = "RateLimiting";

    /// <summary>
    /// Configuration section the gateway's edge rate limiter binds from. Mirrors
    /// <c>MMCA.Common.Aspire</c>'s <c>GatewayRateLimitingSettings.SectionName</c> rather than
    /// referencing it: this AppHost-tier package must not pull in the service-defaults graph
    /// (OpenTelemetry, Redis, the health-check drivers, Serilog) to spell one configuration key, the same reasoning
    /// <c>MMCA.Common.Gateway</c> records for its own independence. A unit test cross-asserts the two
    /// are equal, so a section rename cannot silently orphan the lift.
    /// </summary>
    internal const string GatewayRateLimitingSection = "GatewayRateLimiting";

    /// <summary>
    /// Configuration section the YARP gateway building blocks bind from (mirrors
    /// <c>MMCA.Common.Gateway</c>'s <c>GatewaySettings.SectionName</c>, cross-asserted by the same
    /// test as <see cref="GatewayRateLimitingSection"/>).
    /// </summary>
    internal const string MmcaGatewaySection = "MmcaGateway";

    /// <summary>
    /// Named per-route rate-limiter policy the auth route carries in both consumers' gateway
    /// configuration. A route policy name is app configuration rather than a framework constant, so
    /// this is the one part of the key with no type to derive it from.
    /// </summary>
    internal const string AuthTightPolicyName = "auth-tight";

    /// <summary>
    /// Default Aspire resource name used for the Azure Service Bus emulator container.
    /// </summary>
    public const string DefaultServiceBusEmulatorResourceName = "servicebus";

    /// <summary>
    /// Registry the Azure Service Bus emulator image is pulled from.
    /// </summary>
    public const string ServiceBusEmulatorImageRegistry = "mcr.microsoft.com";

    /// <summary>
    /// Repository of the official Azure Service Bus emulator image.
    /// </summary>
    public const string ServiceBusEmulatorImage = "azure-messaging/servicebus-emulator";

    /// <summary>
    /// Emulator image tag. Pinned to a 2.x build on purpose: the HTTP management plane (port 5300)
    /// that lets a client create its own topics, subscriptions and queues shipped in 2.0.0, and
    /// the Azure Service Bus transport provisions its whole topology through it when its receiver
    /// starts. A silent downgrade to a 1.x image
    /// would leave the broker unusable rather than merely older.
    /// </summary>
    public const string ServiceBusEmulatorImageTag = "2.0.1";

    /// <summary>
    /// Default Aspire resource name used for the MailDev container.
    /// </summary>
    public const string DefaultMailDevResourceName = "maildev";

    /// <summary>
    /// Fixed host port MailDev's web UI is published on. Fixed rather than dynamic because a
    /// developer opens it by hand and the appsettings SMTP defaults are written against the pair.
    /// The value lives in the linked <c>MailDevDefaults</c>, which <c>MMCA.Common.Testing.E2E</c>'s
    /// <c>MailDevInbox</c> reads the inbox from as well, so a port move cannot split the two.
    /// </summary>
    public const int MailDevHttpPort = MMCA.Common.MailDev.MailDevDefaults.HttpPort;

    /// <summary>
    /// Fixed host port MailDev's SMTP listener is published on, matching the <c>Smtp:Port</c>
    /// every consumer's appsettings declares.
    /// </summary>
    public const int MailDevSmtpPort = MMCA.Common.MailDev.MailDevDefaults.SmtpPort;

    /// <summary>
    /// MailDev image tag (<c>maildev/maildev</c>). Pinned because the untagged image drifts: a fresh
    /// pull (CI) took 3.0.0 while a developer's persistent container stayed on 2.2.1, and the REST
    /// path tests read the inbox from moved between the two. 3.x serves the message list at
    /// <c>/api/email</c> (the 2.x <c>/email</c> path returns 404). Move the tag deliberately,
    /// together with any test that reads the MailDev REST API.
    /// </summary>
    public const string MailDevImageTag = "3.0.0";

    extension(IDistributedApplicationBuilder builder)
    {
        /// <summary>
        /// Provisions the local MailDev container: an SMTP sink for development email testing whose
        /// web UI (<c>http://localhost:1080</c>) shows every message the app sent, so a host can run
        /// its real mail path without a relay and without delivering anything.
        /// <para>
        /// Both ports are published on fixed host ports rather than Aspire's dynamic ones: the web UI
        /// is opened by hand and the SMTP port is what each consumer's <c>Smtp:Port</c> setting
        /// names. The container lifetime is persistent so the captured inbox survives an AppHost
        /// restart.
        /// </para>
        /// <para>
        /// The image is pinned to <see cref="MailDevImageTag"/> (3.0.0) so every machine runs the same
        /// MailDev: 3.x serves its REST message list at <c>/api/email</c>, not the 2.x <c>/email</c>.
        /// A persistent container created earlier from another image keeps running until it is removed
        /// (<c>docker rm -f</c> it with the AppHost stopped), so remove it once after a tag change.
        /// </para>
        /// </summary>
        /// <param name="name">The resource name (defaults to <see cref="DefaultMailDevResourceName"/>).</param>
        /// <returns>The MailDev container resource builder, for <c>WaitFor</c> wiring.</returns>
        public IResourceBuilder<ContainerResource> AddMailDev(
            string name = DefaultMailDevResourceName)
        {
            ArgumentNullException.ThrowIfNull(builder);

            return builder.AddContainer(name, "maildev/maildev", MailDevImageTag)
                .WithLifetime(ContainerLifetime.Persistent)
                .WithHttpEndpoint(targetPort: MailDevHttpPort, port: MailDevHttpPort, name: "http")
                .WithEndpoint(targetPort: MailDevSmtpPort, port: MailDevSmtpPort, name: "smtp", scheme: "tcp");
        }

        /// <summary>
        /// Provisions a RabbitMQ container resource with the management plugin enabled and
        /// returns the resource builder for further wiring. Production deployments should
        /// override the connection string via configuration so the same projects can target
        /// Azure Service Bus without changing the AppHost.
        /// </summary>
        /// <param name="name">The resource name (defaults to <see cref="DefaultBrokerResourceName"/>).</param>
        /// <returns>The RabbitMQ resource builder for chaining.</returns>
        public IResourceBuilder<RabbitMQServerResource> AddMessageBroker(
            string name = DefaultBrokerResourceName)
        {
            ArgumentNullException.ThrowIfNull(builder);
            return builder.AddRabbitMQ(name).WithManagementPlugin();
        }

        /// <summary>
        /// Provisions the official Azure Service Bus emulator as a local container, so a development
        /// stack runs the SAME transport production runs. <see cref="AddMessageBroker"/> gives a
        /// developer RabbitMQ, which is fast and dependency-free but is a different broker with
        /// different topology semantics: anything that only breaks on Azure Service Bus (entity
        /// naming limits, topic/subscription provisioning, scheduled redelivery) is invisible locally
        /// until it reaches production. This closes that divergence for hosts that want it, and it is
        /// opt-in rather than the default because the emulator costs a container and a warm-up.
        /// <para>
        /// The emulator keeps its state in SQL Server, so it is wired to an EXISTING SQL Server
        /// resource (<paramref name="sqlServer"/>) rather than starting one of its own: a stack that
        /// already runs SQL Server for its databases should not run a second engine for the broker.
        /// The emulator reaches it over the container network, so only the SQL host name is passed
        /// (the emulator connects on the default port 1433, which is the container's target port).
        /// </para>
        /// <para>
        /// Both planes are published: AMQP (container port
        /// <see cref="ServiceBusEmulatorResource.AmqpTargetPort"/>) carries every publish and
        /// consume, and the HTTP management plane (container port
        /// <see cref="ServiceBusEmulatorResource.AdminTargetPort"/>) is what the Azure Service Bus
        /// transport provisions topology through. Host ports are left to Aspire: nothing outside the stack dials these,
        /// so fixing them would only invite a collision with a stray container.
        /// </para>
        /// <para>
        /// Wire a service to it with the <c>WithBroker</c> overload that takes this resource; that is
        /// what sets <c>MessageBus:Provider=AzureServiceBus</c> plus the two connection settings.
        /// </para>
        /// </summary>
        /// <param name="sqlServer">The SQL Server resource the emulator stores its state in.</param>
        /// <param name="name">
        /// The resource name (defaults to <see cref="DefaultServiceBusEmulatorResourceName"/>). It is
        /// also the container's network alias.
        /// </param>
        /// <returns>The emulator resource builder, for <c>WithBroker</c> / <c>WaitFor</c> wiring.</returns>
        public IResourceBuilder<ServiceBusEmulatorResource> AddServiceBusEmulatorBroker(
            IResourceBuilder<SqlServerServerResource> sqlServer,
            string name = DefaultServiceBusEmulatorResourceName)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(sqlServer);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);

            var resource = new ServiceBusEmulatorResource(name);

            return builder.AddResource(resource)
                // WithImage first: WithImageRegistry updates the image annotation that WithImage
                // creates, and throws when there is none yet.
                .WithImage(ServiceBusEmulatorImage, ServiceBusEmulatorImageTag)
                .WithImageRegistry(ServiceBusEmulatorImageRegistry)
                .WithEndpoint(
                    targetPort: ServiceBusEmulatorResource.AmqpTargetPort,
                    name: ServiceBusEmulatorResource.AmqpEndpointName,
                    scheme: "tcp")
                .WithHttpEndpoint(
                    targetPort: ServiceBusEmulatorResource.AdminTargetPort,
                    name: ServiceBusEmulatorResource.AdminEndpointName)

                // The emulator refuses to start without an explicit EULA acknowledgement. Accepting
                // it here is the same posture the Testcontainers module takes: the image is only ever
                // used for local development and test.
                .WithEnvironment("ACCEPT_EULA", "Y")
                .WithEnvironment(
                    "SQL_SERVER",
                    ReferenceExpression.Create($"{sqlServer.Resource.PrimaryEndpoint.Property(EndpointProperty.Host)}"))
                .WithEnvironment(
                    "MSSQL_SA_PASSWORD",
                    ReferenceExpression.Create($"{sqlServer.Resource.PasswordParameter}"))

                // The emulator's first act is to create its schema, so it cannot start before SQL
                // Server is accepting connections.
                .WaitFor(sqlServer);
        }
    }

    extension<TResource>(IResourceBuilder<TResource> service)
        where TResource : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        /// <summary>
        /// Wires the message-bus connection string and provider env var onto a project
        /// resource so the consuming service's <c>AddBrokerMessaging</c> picks up RabbitMQ
        /// as the active transport. Adds a wait-for so the project does not start until the
        /// broker container is healthy.
        /// </summary>
        /// <param name="broker">The broker resource builder.</param>
        /// <returns>The project resource builder for chaining.</returns>
        public IResourceBuilder<TResource> WithBroker(
            IResourceBuilder<RabbitMQServerResource> broker)
        {
            ArgumentNullException.ThrowIfNull(service);
            ArgumentNullException.ThrowIfNull(broker);

            return service
                .WithReference(broker)
                .WaitFor(broker)
                .WithEnvironment("MessageBus__Provider", "RabbitMq");
        }

        /// <summary>
        /// Wires a service to the local Azure Service Bus emulator instead of RabbitMQ, so the
        /// development stack runs the production transport. Sets
        /// <c>MessageBus:Provider=AzureServiceBus</c>, the AMQP connection string, and the
        /// management-plane address the Azure Service Bus transport needs to build its
        /// administration client. Adds a wait-for so the service does not start before the emulator
        /// container is up.
        /// <para>
        /// The connection string carries <c>UseDevelopmentEmulator=true</c>, which is the marker
        /// the Azure Service Bus transport (<c>AddAzureServiceBusTransport()</c> from <c>MMCA.Common.Azure</c>,
        /// which the service must register) keys its emulator branch off. Everything a real Azure Service Bus
        /// deployment does is left untouched: a production connection string never carries that
        /// suffix, so the emulator path cannot be entered by accident.
        /// </para>
        /// </summary>
        /// <param name="broker">The emulator resource builder.</param>
        /// <returns>The service resource builder for chaining.</returns>
        public IResourceBuilder<TResource> WithBroker(
            IResourceBuilder<ServiceBusEmulatorResource> broker)
        {
            ArgumentNullException.ThrowIfNull(service);
            ArgumentNullException.ThrowIfNull(broker);

            return service
                .WithReference(broker)
                .WaitFor(broker)
                .WithEnvironment("MessageBus__Provider", "AzureServiceBus")
                .WithEnvironment("MessageBus__ConnectionString", broker.Resource.ConnectionStringExpression)
                .WithEnvironment("MessageBus__EmulatorAdminEndpoint", broker.Resource.AdminEndpointExpression);
        }

        /// <summary>
        /// Wires JWKS-based JWT authority discovery onto a project resource. The consuming
        /// service should call <c>AddForwardedJwtBearer(authority, audience, configuration, environment)</c> using the
        /// <c>Authentication__JwtBearer__Authority</c> environment variable that this method sets,
        /// so its JWT bearer middleware fetches the Identity service's JWKS document and
        /// validates tokens against the published RSA public key.
        /// </summary>
        /// <param name="identity">The Identity service project resource builder.</param>
        /// <param name="gateway">
        /// Optional gateway resource. When provided, the JwtBearer authority is set to the gateway's
        /// HTTPS endpoint (which supports HTTP/1.1 + HTTP/2 via ALPN and forwards /.well-known/* to
        /// Identity). When omitted, falls back to Identity's HTTPS endpoint (which is Http2-only
        /// and may reject default HttpClient HTTP/1.1 requests).
        /// </param>
        /// <returns>The project resource builder for chaining.</returns>
        public IResourceBuilder<TResource> WithJwksDiscovery(
            IResourceBuilder<DotnetProjectResource> identity,
            IResourceBuilder<DotnetProjectResource>? gateway = null)
        {
            ArgumentNullException.ThrowIfNull(service);
            ArgumentNullException.ThrowIfNull(identity);

            return service
                .WithReference(identity)
                .WaitFor(identity)
                .WithEnvironment(context =>
                {
                    // Identity (and the other extracted services) listen Http2-only on cleartext so
                    // cross-service gRPC clients can negotiate h2c prior knowledge. The downside is
                    // that the default JwtBearer backchannel HttpClient sends HTTP/1.1, which Kestrel
                    // rejects on Http2-only endpoints. Route the JwtBearer's metadata fetch through
                    // the gateway instead: the gateway terminates TLS, supports both HTTP/1.1 and
                    // HTTP/2 via ALPN, and (per the Gateway forwarder) routes /.well-known/* to
                    // Identity over HTTP/2. So the default HTTP/1.1 backchannel works end-to-end.
                    //
                    // Fallback when no gateway is passed: use Identity's HTTPS endpoint. ALPN will
                    // negotiate HTTP/2 with a default HttpClient — same caveat about HTTP/1.1
                    // clients on Http2-only endpoints applies, so callers should prefer the gateway.
                    var endpoint = gateway is not null
                        ? gateway.GetEndpoint("https")
                        : identity.GetEndpoint("https");
                    context.EnvironmentVariables["Authentication__JwtBearer__Authority"] = endpoint;
                });
        }
    }

    extension(IResourceBuilder<DotnetProjectResource> identity)
    {
        /// <summary>
        /// CI/E2E only: forwards an ephemeral RSA keypair from the AppHost's own environment to the
        /// Identity service so it can sign RS256 tokens. The signing keys are normally supplied via
        /// user-secrets (local) or Key Vault (prod); E2E workflows generate a throwaway keypair and pass
        /// it through the <c>E2E_JWT_PRIVATE_KEY_PEM</c> / <c>E2E_JWT_PUBLIC_KEY_PEM</c> environment
        /// variables. When both are present this maps them onto <c>Jwt__RsaPrivateKeyPem</c> /
        /// <c>Jwt__RsaPublicKeyPem</c> / <c>Jwks__RsaPublicKeyPem</c>; without the forwarding every CI
        /// login/register fails ("No supported key formats were found") and the readiness gate times
        /// out. No-op locally and in prod (vars absent, so user-secrets / Key Vault are used).
        /// </summary>
        /// <returns>The Identity resource builder for chaining.</returns>
        public IResourceBuilder<DotnetProjectResource> WithE2eRsaKeys()
        {
            ArgumentNullException.ThrowIfNull(identity);

            var privateKey = Environment.GetEnvironmentVariable("E2E_JWT_PRIVATE_KEY_PEM");
            var publicKey = Environment.GetEnvironmentVariable("E2E_JWT_PUBLIC_KEY_PEM");
            if (string.IsNullOrWhiteSpace(privateKey) || string.IsNullOrWhiteSpace(publicKey))
            {
                return identity;
            }

            return identity
                .WithEnvironment("Jwt__RsaPrivateKeyPem", privateKey)
                .WithEnvironment("Jwt__RsaPublicKeyPem", publicKey)
                .WithEnvironment("Jwks__RsaPublicKeyPem", publicKey);
        }

        /// <summary>
        /// CI/E2E only: lifts the per-IP registration throttle on the Identity service
        /// (<c>LoginProtectionSettings.MaxRegistrationsPerIpPerHour</c>, default 10) to
        /// <see cref="E2eRegistrationsPerIpPerHour"/> when the E2E workflow asks for it. An E2E suite
        /// registers far more than ten accounts from a single localhost IP, so the production default
        /// refuses every register test past the tenth and the failures look like broken registration
        /// rather than the anti-abuse control doing its job. Mirrors the value the integration
        /// fixtures use.
        /// <para>
        /// The same trigger also lifts the service's per-IP auth limiter
        /// (<c>RateLimitingSettings.AuthIpPermitLimit</c>, default 30 a minute) to
        /// <see cref="E2eAuthIpPermitLimit"/>. The whole suite arrives from one loopback IP, and with
        /// passkeys offered every visit to the login page spends one auth-ip permit on the passkey
        /// autofill options call before the login itself spends another, so the suite runs out of
        /// permits and its logins fail with 429. Production keeps the limit from the service's own
        /// configuration.
        /// </para>
        /// <para>
        /// The trigger is the <c>E2E_LIFT_REGISTRATION_THROTTLE</c> environment variable (set by the
        /// E2E workflow) OR <see cref="E2eForceWebAssemblyTriggerVariable"/> (a forced-WebAssembly
        /// run implies the same registration volume). Both are absent locally by default and in
        /// production, so this is a no-op there and safe to call unconditionally.
        /// </para>
        /// </summary>
        /// <returns>The Identity resource builder for chaining.</returns>
        public IResourceBuilder<DotnetProjectResource> WithE2eRegistrationThrottleLift()
        {
            ArgumentNullException.ThrowIfNull(identity);

            var lift = IsTrue(E2eLiftTriggerVariable) || IsTrue(E2eForceWebAssemblyTriggerVariable);

            return lift
                ? identity
                    .WithEnvironment(
                        "LoginProtection__MaxRegistrationsPerIpPerHour",
                        E2eRegistrationsPerIpPerHour.ToString(CultureInfo.InvariantCulture))
                    .WithEnvironment(
                        $"{RateLimitingSection}__AuthIpPermitLimit",
                        E2eAuthIpPermitLimit.ToString(CultureInfo.InvariantCulture))
                : identity;
        }
    }

    extension(IResourceBuilder<DotnetProjectResource> ui)
    {
        /// <summary>
        /// CI/E2E only: pins the UI host to InteractiveServer for the suite by setting
        /// <c>E2E__ForceServer=true</c> on the UI resource, so no page boots the WASM bundle. Under
        /// InteractiveAuto the post-login second page load switches to the background-downloaded WASM
        /// runtime, whose boot on a shared 2-core CI runner exceeds every suite wait. The UI host reads
        /// <c>E2E:ForceServer</c> itself; this method only forwards the switch.
        /// <para>
        /// The trigger is the <see cref="E2eForceServerTriggerVariable"/> environment variable (set by
        /// the E2E workflow, absent locally and in production, so this is a no-op there). When
        /// <see cref="E2eForceWebAssemblyTriggerVariable"/> also reads "true" nothing is written:
        /// forced WebAssembly wins.
        /// </para>
        /// </summary>
        /// <returns>The UI resource builder for chaining.</returns>
        public IResourceBuilder<DotnetProjectResource> WithE2eForceServer()
        {
            ArgumentNullException.ThrowIfNull(ui);

            var force = IsTrue(E2eForceServerTriggerVariable) && !IsTrue(E2eForceWebAssemblyTriggerVariable);

            return force
                ? ui.WithEnvironment(E2eForceServerConfigurationKey, "true")
                : ui;
        }

        /// <summary>
        /// Local runs only: pins the UI host to InteractiveWebAssembly by setting
        /// <c>E2E__ForceWebAssembly=true</c> on the UI resource, so every interactive page boots the
        /// WebAssembly runtime (the way to exercise the client render path end to end). The UI host
        /// reads <c>E2E:ForceWebAssembly</c> itself (<c>E2eRenderMode.Resolve</c> in
        /// MMCA.Common.UI.Web); this method only forwards the switch.
        /// <para>
        /// The trigger is the <see cref="E2eForceWebAssemblyTriggerVariable"/> environment variable,
        /// read case-insensitively. Absent in CI and in production, so this is a no-op there and safe
        /// to call unconditionally.
        /// </para>
        /// </summary>
        /// <returns>The UI resource builder for chaining.</returns>
        public IResourceBuilder<DotnetProjectResource> WithE2eForceWebAssembly()
        {
            ArgumentNullException.ThrowIfNull(ui);

            return IsTrue(E2eForceWebAssemblyTriggerVariable)
                ? ui.WithEnvironment(E2eForceWebAssemblyConfigurationKey, "true")
                : ui;
        }
    }

    extension(IResourceBuilder<DotnetProjectResource> service)
    {
        /// <summary>
        /// CI/E2E only: lifts the gateway's edge rate limiter (the <c>GatewayRateLimiting</c> per-client-IP
        /// fixed window chained with the replica-wide concurrency ceiling, plus the tighter named
        /// <c>auth-tight</c> route policy) to allowances no suite can reach.
        /// <para>
        /// The whole E2E suite arrives from ONE loopback client IP, so the per-IP window that protects
        /// production from a single-source flood reads the suite itself as that flood (2026-08-18 ADC run
        /// 32185349945: 12 login failures once the window saturated). The named auth policy has the same
        /// problem for the same reason: the suite logs in and registers far more often than a human ever
        /// would, all from the one loopback IP the policy partitions on, so the anti-credential-stuffing
        /// window would read the suite as the attack. Production keeps the real limits from the gateway's
        /// own <c>appsettings.json</c>.
        /// </para>
        /// <para>
        /// The trigger is the same <c>E2E_LIFT_REGISTRATION_THROTTLE</c> environment variable the Identity
        /// throttle lift reads (set by the E2E workflow) OR <see cref="E2eForceWebAssemblyTriggerVariable"/>
        /// (a forced-WebAssembly run implies the same request volume). Both are absent locally by default
        /// and in production, so this is a no-op there and safe to call unconditionally. A silent
        /// regression here surfaces as login/register E2E reds, never as a build failure.
        /// </para>
        /// </summary>
        /// <returns>The gateway resource builder for chaining.</returns>
        public IResourceBuilder<DotnetProjectResource> WithE2eGatewayRateLimitLift()
        {
            ArgumentNullException.ThrowIfNull(service);

            var lift = IsTrue(E2eLiftTriggerVariable) || IsTrue(E2eForceWebAssemblyTriggerVariable);

            if (!lift)
            {
                return service;
            }

            return service
                .WithEnvironment(
                    $"{GatewayRateLimitingSection}__PermitLimit",
                    E2eGatewayPermitLimit.ToString(CultureInfo.InvariantCulture))
                .WithEnvironment(
                    $"{GatewayRateLimitingSection}__GlobalConcurrencyLimit",
                    E2eGatewayGlobalConcurrencyLimit.ToString(CultureInfo.InvariantCulture))
                .WithEnvironment(
                    $"{MmcaGatewaySection}__RateLimiterPolicies__{AuthTightPolicyName}__PermitLimit",
                    E2eAuthTightPermitLimit.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Wires a service project to its own SQL Server database ("database per microservice", ADR-006).
        /// References the given database and injects its connection string as
        /// <c>DataSources__{logicalName}__SQLServerConnectionString</c>, which feeds the MMCA.Common
        /// multi-database routing (entities whose logical source matches <paramref name="logicalName"/>
        /// resolve to this database).
        /// <para>
        /// That one entry is the whole configuration: with no top-level connection string, the single
        /// database a host declares this way also becomes its <c>Default</c> source, so the framework's
        /// own tables and the readiness health check both land on it, and the logical name collapses
        /// onto Default: one context, one change tracker, one migration set per service.
        /// </para>
        /// </summary>
        /// <param name="database">The service's own database resource.</param>
        /// <param name="logicalName">The module's logical data source name (e.g. <c>"Catalog"</c>).</param>
        /// <returns>The service resource builder for chaining.</returns>
        public IResourceBuilder<DotnetProjectResource> WithSQLServerDataSource(
            IResourceBuilder<SqlServerDatabaseResource> database,
            string logicalName)
        {
            ArgumentNullException.ThrowIfNull(service);
            ArgumentNullException.ThrowIfNull(database);
            ThrowIfInvalidLogicalName(logicalName);

            return service
                .WithReference(database)
                .WaitFor(database)
                .WithEnvironment($"DataSources__{logicalName}__SQLServerConnectionString", database.Resource.ConnectionStringExpression);
        }

        /// <summary>
        /// Wires a service project to its own PostgreSQL database ("database per microservice",
        /// ADR-006), the PostgreSQL peer of <see cref="WithSQLServerDataSource"/>. References the
        /// given database and injects its connection string as
        /// <c>DataSources__{logicalName}__PostgreSQLConnectionString</c>, which feeds the MMCA.Common
        /// multi-database routing (entities whose logical source matches <paramref name="logicalName"/>
        /// resolve to this database).
        /// <para>
        /// That one entry is the whole configuration, exactly as it is for SQL Server: with no
        /// top-level connection string, the single database a host declares this way also becomes its
        /// <c>Default</c> source, so the framework's own tables and the readiness health check both
        /// land on it, and the logical name collapses onto Default.
        /// </para>
        /// </summary>
        /// <param name="database">The service's own database resource.</param>
        /// <param name="logicalName">The module's logical data source name (e.g. <c>"Catalog"</c>).</param>
        /// <returns>The service resource builder for chaining.</returns>
        public IResourceBuilder<DotnetProjectResource> WithPostgreSQLDataSource(
            IResourceBuilder<PostgresDatabaseResource> database,
            string logicalName)
        {
            ArgumentNullException.ThrowIfNull(service);
            ArgumentNullException.ThrowIfNull(database);
            ThrowIfInvalidLogicalName(logicalName);

            return service
                .WithReference(database)
                .WaitFor(database)
                .WithEnvironment($"DataSources__{logicalName}__PostgreSQLConnectionString", database.Resource.ConnectionStringExpression);
        }

        /// <summary>
        /// Wires a service project to an Azure Cosmos DB database for a given logical data source
        /// (polyglot persistence — entities whose configuration inherits <c>EntityTypeConfigurationCosmos</c>
        /// and resolve to <paramref name="logicalName"/> are stored here). Injects:
        /// <list type="bullet">
        ///   <item><c>DataSources__{logicalName}__CosmosConnectionString</c> — the account connection
        ///   string the multi-database resolver hands to <c>CosmosDbContext.UseCosmos(...)</c>.</item>
        ///   <item><c>DataSources__{logicalName}__CosmosDatabaseName</c> — the Cosmos database name
        ///   (<c>UseCosmos</c> takes the database separately from the connection string).</item>
        /// </list>
        /// Unlike SQL Server, a service typically uses Cosmos for ONE module alongside its SQL Server
        /// source, so this is layered on top of (not instead of) <see cref="WithSQLServerDataSource"/>.
        /// </summary>
        /// <param name="database">The Cosmos database resource (from <c>AddAzureCosmosDB(...).AddCosmosDatabase(...)</c>).</param>
        /// <param name="logicalName">The module's logical data source name (e.g. <c>"Conference"</c>).</param>
        /// <returns>The service resource builder for chaining.</returns>
        public IResourceBuilder<DotnetProjectResource> WithCosmosDataSource(
            IResourceBuilder<AzureCosmosDBDatabaseResource> database,
            string logicalName)
        {
            ArgumentNullException.ThrowIfNull(service);
            ArgumentNullException.ThrowIfNull(database);
            ThrowIfInvalidLogicalName(logicalName);

            return service
                .WithReference(database)
                .WaitFor(database)
                .WithEnvironment($"DataSources__{logicalName}__CosmosConnectionString", database.Resource.ConnectionStringExpression)
                .WithEnvironment($"DataSources__{logicalName}__CosmosDatabaseName", database.Resource.DatabaseName);
        }

        /// <summary>
        /// Wires a service project to a SQLite database file for a given logical data source (polyglot
        /// persistence — entities whose configuration inherits <c>EntityTypeConfigurationSqlite</c> and
        /// resolve to <paramref name="logicalName"/> are stored here). SQLite has no Aspire container
        /// resource (it is an in-process file), so this only injects the connection-string env var
        /// <c>DataSources__{logicalName}__SqliteConnectionString</c> (<c>Data Source=&lt;path&gt;</c>),
        /// which is handed to <c>SqliteDbContext.UseSqlite(...)</c>.
        /// </summary>
        /// <param name="logicalName">The module's logical data source name (e.g. <c>"Conference"</c>).</param>
        /// <param name="filePath">The absolute path to the SQLite database file.</param>
        /// <returns>The service resource builder for chaining.</returns>
        public IResourceBuilder<DotnetProjectResource> WithSqliteDataSource(
            string logicalName,
            string filePath)
        {
            ArgumentNullException.ThrowIfNull(service);
            ThrowIfInvalidLogicalName(logicalName);
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

            var connectionString = $"Data Source={filePath}";

            return service
                .WithEnvironment($"DataSources__{logicalName}__SqliteConnectionString", connectionString);
        }
    }

    /// <summary>
    /// Rejects a logical data source name that cannot bind: null, empty or whitespace (an empty
    /// <c>DataSources</c> key, which the service refuses at startup), or one carrying <c>:</c> or
    /// <c>__</c>, which nests the connection string under another key, so the service sees no usable
    /// named source and silently falls back to a top-level connection string if it has one. Failing here
    /// puts the error at AppHost time, beside the call that caused it.
    /// </summary>
    /// <param name="logicalName">The module's logical data source name.</param>
    /// <exception cref="ArgumentException">The name is blank or is not a single configuration key segment.</exception>
    private static void ThrowIfInvalidLogicalName(string logicalName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalName);

        if (logicalName.Contains(':', StringComparison.Ordinal) || logicalName.Contains("__", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The logical data source name '{logicalName}' must be a single configuration key segment: ':' and '__' nest it under another key, so the service would bind no named data source.",
                nameof(logicalName));
        }
    }

    /// <summary>
    /// Reads one E2E trigger variable from the AppHost's own environment: only "true" (any case)
    /// switches it on; absent, empty or any other value leaves it off.
    /// </summary>
    private static bool IsTrue(string variable) =>
        string.Equals(Environment.GetEnvironmentVariable(variable), "true", StringComparison.OrdinalIgnoreCase);
}
