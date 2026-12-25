using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Infrastructure.Storage;
using MMCA.Common.Application.Messaging;
using MMCA.Common.DependencyInjection;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Mail;
using MMCA.Common.Infrastructure.Messaging;
using MMCA.Common.Infrastructure.Messaging.Consumers;
using MMCA.Common.Infrastructure.Notifications.Live;
using MMCA.Common.Infrastructure.Notifications.Push;
using MMCA.Common.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DataSources.Engines;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Repositories;
using MMCA.Common.Infrastructure.Persistence.Repositories.Factory;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Infrastructure.Storage;
using MMCA.Common.Shared.Globalization;
using MMCA.Common.Shared.Identifiers;

namespace MMCA.Common.Infrastructure;

/// <summary>
/// Infrastructure layer DI registration. Uses C# extension blocks (<c>extension(T)</c>) to add methods
/// directly to <see cref="IServiceCollection"/>.
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "False positive: with multiple extension(T) blocks in one static class, CA1708 flags the compiler-generated grouping members as case-colliding. No user-visible identifier differs only by case.")]
public static partial class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers all common infrastructure services: persistence (DbContexts, UoW, repositories),
        /// caching, authentication services, and settings bindings.
        /// </summary>
        /// <param name="configuration">Application configuration for binding options sections.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddInfrastructure(IConfiguration configuration)
        {
            // The supported culture list (ADR-027) is a startup-initialized static source: the domain's
            // preferred-culture invariant reads it without dependency injection. Absent means en-US + es.
            SupportedCultures.Configure(
                configuration.GetSection(SupportedCultures.ConfigurationKey).GetChildren().Select(static c => c.Value));

            services.TryAddSingleton<IEntityConfigurationAssemblyProvider, DefaultEntityConfigurationAssemblyProvider>();
            services.TryAddSingleton<IDataSourceService, DataSourceService>();

            // EF SaveChanges interceptors — registered as singletons because they are
            // stateless (per-save state is stored in ConditionalWeakTable keyed by context).
            services.TryAddSingleton<AuditSaveChangesInterceptor>();
            services.TryAddSingleton<DomainEventSaveChangesInterceptor>();

            // Always registered, like the other two: it is a no-op for every entity that does not
            // carry ITenantEntity, so a host that never adopts tenancy pays nothing, while a host
            // that does can never accidentally leave the write-side guard off.
            services.TryAddSingleton<TenantSaveChangesInterceptor>();

            services.AddOptions<ConnectionStringSettings>()
                .Bind(configuration.GetSection(ConnectionStringSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // The "a host must reach some database" rule cannot be a data annotation: it spans the
            // ConnectionStrings section AND the DataSources one, so a SQLite-only host that declares
            // its databases as named sources is legitimate while a host declaring none anywhere is
            // not. TryAddEnumerable, like the tenancy validator: two modules calling
            // AddInfrastructure must not run the same validation twice.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IValidateOptions<ConnectionStringSettings>, ConnectionStringSettingsValidator>());

            // Named data sources for database-per-microservice routing. A root-level dictionary
            // section does not bind through the options pipeline, so build the settings directly.
            var dataSourcesSettings = new DataSourcesSettings(
                configuration.GetSection(DataSourcesSettings.SectionName)
                    .Get<Dictionary<string, DataSourceEntrySettings>>());
            services.TryAddSingleton(dataSourcesSettings);
            services.TryAddSingleton<IDataSourceResolver, DataSourceResolver>();
            services.TryAddSingleton<IEntityDataSourceRegistry, EntityDataSourceRegistry>();

            // Which databases the framework table sweeps visit (outbox, internal commands, audit
            // trail), shared by every processor, cleanup service and operator surface over them.
            services.TryAddSingleton<FrameworkTableTargets>();

            services.AddOptions<SmtpSettings>()
                .Bind(configuration.GetSection(SmtpSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // Register our custom IDbContextFactory (scoped — one per request) and the singleton
            // physical factory that creates raw contexts per physical data source.
            // NEVER convert the physical factory to EF context pooling (AddPooledDbContextFactory):
            // each context instance carries per-source constructor state (PhysicalDataSource) that
            // pooling would silently reuse across databases.
            services.TryAddScoped<IDbContextFactory, DbContextFactory>();
            services.TryAddSingleton<IPhysicalDbContextFactory, PhysicalDbContextFactory>();

            services.TryAddSingleton<IQueryableExecutor, EFQueryableExecutor>();

            // Sibling of the queryable executor for the reads LINQ cannot express. Scoped, not
            // singleton: it reaches the scope's own context through IDbContextFactory, so a statement
            // shares the caller's connection and any transaction an ITransactional command opened.
            AddRawSqlQueryExecutor(services, configuration, dataSourcesSettings);

            // Stateless classifier for a save rejected by a unique index, so a handler that lost an
            // insert race can answer with its own conflict instead of a raw 500. TryAdd, so a host
            // on another engine can register its own implementation first and keep it.
            services.TryAddSingleton<IUniqueConstraintViolationDetector, Persistence.SqlServerUniqueConstraintViolationDetector>();

            // Sibling classifier for a save rejected by a moved concurrency token, so a handler that
            // claims work by writing a row can recognise losing that claim without catching an EF
            // exception type in the Application layer. TryAdd, like the one above.
            services.TryAddSingleton<IConcurrencyConflictDetector, Persistence.EfCoreConcurrencyConflictDetector>();

            services.TryAddScoped(typeof(IRepository<,>), typeof(EFRepository<,>));
            services.TryAddScoped<IRepositoryFactory, RepositoryFactory>();
            services.TryAddScoped<IUnitOfWork, UnitOfWork>();

            // The explicit audit-trail writer (a personal-data export records itself through it).
            // Always registered so a handler can depend on it unconditionally; it is inert until
            // AddAuditTrail and AuditTrail:Enabled put the trail table in the model.
            services.TryAddScoped<IAuditTrailWriter, Persistence.AuditTrail.AuditTrailWriter>();

            // Assembly scan: discovers all EF entity configurations from this assembly and registers
            // them as their implemented interfaces (scoped, matching DbContext lifetime).
            services.AddAssignableTypes(
                typeof(ClassReference).Assembly,
                typeof(IEntityTypeConfigurationBase<,>),
                ScanRegistration.ImplementedInterfaces,
                ServiceLifetime.Scoped);

            services.AddCaching(configuration);

            // Relational persistence settings (SQL command timeout, and the Development-only
            // sensitive-data logging request). Optional: a host that omits the section gets the defaults.
            services.AddOptions<PersistenceSettings>()
                .Bind(configuration.GetSection(PersistenceSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            services.AddOptions<OutboxSettings>()
                .Bind(configuration.GetSection(OutboxSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // The consumer inbox's own retention (its dedup horizon), separate from the outbox's.
            services.AddOptions<Persistence.Inbox.InboxSettings>()
                .Bind(configuration.GetSection(Persistence.Inbox.InboxSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // The inbox as this host runs it (wired or not, and its horizon), resolved once so the
            // cleanup sweep and the republish guard read the same rule.
            services.TryAddSingleton(sp => new Persistence.Inbox.InboxPosture(
                sp.GetRequiredService<IOptions<MessageBusSettings>>().Value,
                sp.GetRequiredService<IOptions<Persistence.Inbox.InboxSettings>>().Value));

            services.AddOptions<Auth.LoginProtectionSettings>()
                .Bind(configuration.GetSection(Auth.LoginProtectionSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();
            services.TryAddScoped<Application.Auth.ILoginProtectionService, Auth.LoginProtectionService>();

            services.AddOptions<Application.Auth.PasswordResetSettings>()
                .Bind(configuration.GetSection(Application.Auth.PasswordResetSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();
            services.TryAddScoped<Application.Auth.IPasswordResetTokenService, Auth.PasswordResetTokenService>();

            // Multi-device refresh sessions (BR-205/206). Scoped, like the unit of work it shares a
            // DbContext with, so a login and its session insert commit together.
            services.AddOptions<Application.Auth.RefreshSessionSettings>()
                .Bind(configuration.GetSection(Application.Auth.RefreshSessionSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();
            services.TryAddScoped<Application.Auth.IRefreshSessionStore, Persistence.Auth.EFRefreshSessionStore>();

            // The table's model contributor (ADR-148), registered beside the settings it reads: inert
            // until RefreshSessions:Enabled, and then only on the source RefreshSessions:DataSourceName
            // names. The same holds for the view-as and passkey contributors below.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<Persistence.DbContexts.IModelContributor, Persistence.Auth.RefreshSessionModelContributor>());

            // The data-subject export's sign-in sessions section, over the same store, so every app
            // with an export handler includes the session metadata it holds with no app code. Inert on
            // a host with no export handler: nothing resolves the section there.
            services.AddUserDataExportSection<Application.Users.UseCases.ExportUserData.RefreshSessionUserDataExportSection>();

            // Issues, rotates and revokes the token pair over that store; AuthenticationServiceBase
            // delegates every session decision to it. Scoped for the same reason as the store.
            services.TryAddScoped<Application.Auth.Sessions.IAuthSessionIssuer>(Persistence.Tenancy.TenantStampingTokenService.CreateIssuer);

            // The administrator's read-only view of another account's live sessions, over the same
            // store (UsersAdminControllerBase resolves it per action). Scoped for the same reason.
            services.TryAddScoped<Application.Auth.Administration.IUserSessionsAdministrationService, Application.Auth.Administration.UserSessionsAdministrationService>();

            // Read-only view-as support access (ADR-137). Bound and registered on every host so the
            // controller actions can answer 404 and the sign-in history can read through the store;
            // with ViewAs:Enabled false (the default), or ViewAs:HostsGrantStore false (a multi-service
            // host's services other than Identity), the table is in no model and the store answers as
            // if no grant existed. The account reader (IViewAsSubjectResolver) is the consumer's.
            services.AddOptions<Application.Auth.ViewAs.ViewAsSettings>()
                .Bind(configuration.GetSection(Application.Auth.ViewAs.ViewAsSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();
            services.TryAddScoped<Application.Auth.ViewAs.IViewAsGrantStore, Persistence.Auth.EFViewAsGrantStore>();
            services.TryAddScoped<Application.Auth.ViewAs.IViewAsService, Application.Auth.ViewAs.ViewAsService>();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<Persistence.DbContexts.IModelContributor, Persistence.Auth.ViewAsGrantModelContributor>());

            // Passkey rows (ADR-139), the view-as precedent: registered on every host and inert, because
            // only the opt-in MMCA.Common.Passkeys package's AddPasskeys registers the ceremony service that
            // reads them, and the table is mapped only while Passkeys:Enabled is true.
            services.TryAddScoped<Application.Auth.Passkeys.IPasskeyCredentialStore, Persistence.Auth.EFPasskeyCredentialStore>();

            // The passkey table's contributor lives here rather than in AddPasskeys because the opt-in
            // package references the application layer only; with no AddPasskeys call the settings read
            // as their defaults (disabled), so no model changes.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<Persistence.DbContexts.IModelContributor, Persistence.Auth.PasskeyCredentialModelContributor>());

            // Retention sweep, gated on the same flag that maps the table. Registering it
            // unconditionally would start a periodic sweep (every CleanupIntervalHours, default 6) in
            // every service of a modular host, all but
            // one of which has no RefreshSessions table to sweep.
            if (configuration.GetSection(Application.Auth.RefreshSessionSettings.SectionName)
                    .Get<Application.Auth.RefreshSessionSettings>()?.Enabled == true)
            {
                services.AddHostedService<Persistence.Auth.RefreshSessionCleanupService>();
            }

            services.AddOptions<MessageBusSettings>()
                .Bind(configuration.GetSection(MessageBusSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            services.AddOptions<JwksSettings>()
                .Bind(configuration.GetSection(JwksSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();
            services.TryAddSingleton<IJwksProvider, RsaJwksProvider>();

            // Fails the host at start on a bad event-upcaster registration graph (duplicate source,
            // self-map, cycle) instead of dead-lettering the first retired-contract message.
            // TryAddEnumerable (what AddHostedService also does): two modules calling AddInfrastructure
            // must not run the same validation twice.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, EventUpcasterStartupValidator>());

            // Fails the host at start on a navigation the data source cannot include (cross-database,
            // non-relational, or an unmapped target) that no INavigationPopulator loads, instead of
            // every read with includes returning it empty. A host whose navigations all share one
            // relational database resolves nothing. TryAddEnumerable for the same reason as above.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, Persistence.Navigation.NavigationPopulatorStartupValidator>());

            // One Information line per host start naming the resolved posture (version, engines, bus
            // with its ProvisionTopology value, cache, tenancy). Every service host passes through
            // here; TryAddEnumerable keeps it to one line when several modules call AddInfrastructure.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, Configuration.StartupConfigurationSummaryService>());

            // Startup tripwire: an enabled NativePush section whose sender still resolves to the inert
            // core default means the vendor adapter call is missing (the implementation lives in
            // MMCA.Common.Azure, MMCA.Common.Aws or MMCA.Common.Gcp). Fails the host naming the call instead of letting it run with pushes
            // dropped. An enabled Passkeys, MachineClients or AuditTrail section without its registration call
            // fails the same way. FileStorage is deliberately not checked; CloudAdapterTripwire says why.
            services.AddOptions<Configuration.CloudAdapterTripwireOptions>().ValidateOnStart();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IValidateOptions<Configuration.CloudAdapterTripwireOptions>, Configuration.CloudAdapterTripwire>());

            services.TryAddSingleton<Persistence.Outbox.Processing.IOutboxSignal, Persistence.Outbox.Processing.OutboxSignal>();

            // The outbox is a transport decision, not a persistence one: a broker deployment cannot
            // deliver without it, while a single-process host dispatches every event inside the
            // process that raised it and pays two hosted services, a table and a poll loop for a hop
            // it never takes. MessageBusSettings.IsOutboxEnabled resolves that per transport (see
            // the settings for the full rationale); the OutboxMessages table stays mapped either
            // way, so flipping the flag is never a migration.
            var messageBusSettings = configuration.GetSection(MessageBusSettings.SectionName).Get<MessageBusSettings>()
                ?? new MessageBusSettings();
            EnsureOutboxAvailableForProvider(messageBusSettings);

            if (messageBusSettings.IsOutboxEnabled)
            {
                services.AddHostedService<Persistence.Outbox.Processing.OutboxProcessor>();
                services.AddHostedService<Persistence.Outbox.Administration.OutboxCleanupService>();
            }
            else
            {
                services.AddHostedService<Persistence.Outbox.Administration.OutboxDisabledNoticeService>();
            }

            // Operator surface over the same outbox tables: list, replay and count. Scoped, because
            // it creates one child scope per data source it visits and holds no state of its own.
            services.TryAddScoped<Application.Interfaces.Infrastructure.Persistence.IOutboxAdministration,
                Persistence.Outbox.Administration.OutboxAdministration>();

            AddInternalCommands(services, configuration);

            services.AddServices();

            // The impersonation decorator must wrap whatever ICurrentUserService is registered, so it
            // goes on AFTER AddServices() has run its TryAddScoped. Guarded so a host whose modules
            // each call AddInfrastructure does not stack one wrapper per call.
            if (!services.Any(d => d.ServiceType == typeof(Context.ScopedUserOverride)))
            {
                services.AddScoped<Context.ScopedUserOverride>();
                services.TryDecorateWith<ICurrentUserService, Context.ImpersonatingCurrentUserService>();
            }

            return services;
        }

        /// <summary>
        /// Enables multi-tenancy: binds the <c>Tenancy</c> settings section, validates it at
        /// startup, and turns on tenant resolution at the API edge.
        /// </summary>
        /// <param name="configuration">Application configuration for binding the <c>Tenancy</c> section.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// <para>
        /// This call binds configuration; it does not install isolation. The <c>Tenant</c> query
        /// filter, <see cref="TenantSaveChangesInterceptor"/> and <see cref="ITenantContext"/> are
        /// always present, with or without it. They do nothing to an entity that is not an
        /// <c>ITenantEntity</c>, and they fail closed for one that is: until a tenant is resolved (or
        /// the scope is declared all-tenants) its rows are neither read nor written.
        /// </para>
        /// <para>
        /// What this DOES switch on is resolution: with <c>Tenancy:Enabled</c> true,
        /// <c>TenantResolutionMiddleware</c> reads the tenant from the configured claim (and from
        /// the header only when <c>Tenancy:ResolutionOrder</c> lists <c>Header</c> explicitly AND
        /// <c>Tenancy:TrustTenantHeader</c> is true) and,
        /// by default (<c>Tenancy:RequireTenant</c>), rejects a request that carries none.
        /// </para>
        /// <para>
        /// <b>Database-per-tenant is configuration only.</b> A tenant listed under
        /// <c>Tenancy:Tenants:{id}:DataSources:{sourceName}</c> is routed to its own database for
        /// that source; a tenant with no entry shares the database and is isolated by the filter.
        /// The override keys are PHYSICAL data source names, and startup validation fails the host
        /// when one names a source that does not exist, because the alternative is a silent fall
        /// back to the shared database.
        /// </para>
        /// </remarks>
        public IServiceCollection AddMultiTenancy(IConfiguration configuration)
        {
            var section = configuration.GetSection(TenancySettings.SectionName);

            // The binder silently drops a list element it cannot convert, so a strategy name the
            // enum does not define (the removed "Host", a typo) would otherwise vanish and leave the
            // default order in force. The raw values are checked instead, failing the boot.
            services.AddOptions<TenancySettings>()
                .Bind(section)
                .ValidateDataAnnotations()
                .Validate(
                    _ => !TenancySettingsValidator.HasUnknownConfiguredStrategy(section),
                    "Tenancy:ResolutionOrder names an unknown resolution strategy. Use \"Claim\" and/or \"Header\".")
                .ValidateOnStart();

            // TryAddEnumerable: two modules calling this must not run the same validation twice.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IValidateOptions<TenancySettings>, TenancySettingsValidator>());

            return services;
        }

        /// <summary>
        /// Registers application services: the HTTP context accessor, correlation and tenant context,
        /// current user, token, password hashing, the in-process event and message bus, email, time
        /// provider, and the inert push, live-channel, native-push (sender and device registrar) and
        /// file-storage defaults.
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddServices()
        {
            services.AddHttpContextAccessor();

            services.TryAddScoped<ICorrelationContext, CorrelationContext>();

            // Registered whether or not the host called AddMultiTenancy, so every reader (the query
            // filter's accessor, the save interceptor, the caching decorators) can always resolve it.
            // An unresolved tenant is NOT "no tenancy": it fails closed, so a tenant-owned query reads
            // no rows rather than every tenant's. The always-on registration costs one object per scope
            // and removes a whole class of "works until someone forgets the opt-in" bug.
            services.TryAddScoped<ITenantContext, TenantContext>();

            services.TryAddScoped<ICurrentUserService, CurrentUserService>();
            // Singleton: TokenService owns RSA or ECDsa handles disposed in IDisposable.Dispose.
            // A scoped lifetime would dispose the underlying key at end-of-request while
            // Microsoft.IdentityModel.Tokens' static CryptoProviderCache still held the cached
            // AsymmetricSignatureProvider that wrapped it, throwing ObjectDisposedException on
            // the next asymmetric sign. Constructor depends only on singletons (the JWT and JWKS options, the
            // permission registry, TimeProvider and a logger) and the service is stateless after
            // construction, so singleton is correct.
            services.TryAddSingleton<ITokenService, TokenService>();
            services.TryAddSingleton<IPasswordHasher, PasswordHasher>();
            services.TryAddScoped<IEventBus, InProcessEventBus>();

            // IMessageBus is the transport abstraction integration events are published through:
            // OutboxProcessor drains outbox rows through it. The default registration is
            // InProcessMessageBus; a service host calls AddBrokerMessaging(...) from its Program.cs
            // to swap in the broker-backed BrokerMessageBus for microservice deployments.
            services.TryAddScoped<IMessageBus, InProcessMessageBus>();

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddTransient<IEmailSender, SmtpEmailSender>();
            services.TryAddTransient<IPushNotificationSender, NullPushNotificationSender>();
            services.TryAddTransient<ILiveChannelPublisher, NullLiveChannelPublisher>();

            // Native push (ADR-044) defaults to inert no-ops; a vendor adapter swaps in a real
            // implementation (AddAzureNotificationHubsPush from MMCA.Common.Azure, AddAmazonSnsPush
            // from MMCA.Common.Aws, AddFirebaseCloudMessagingPush from MMCA.Common.Gcp, each when its
            // NativePush configuration is enabled and complete).
            services.TryAddTransient<INativePushSender, NullNativePushSender>();
            services.TryAddTransient<IPushDeviceRegistrar, NullPushDeviceRegistrar>();

            // Managed file storage (ADR-045): unconfigured default swapped by a storage adapter
            // (AddAzureBlobFileStorage from MMCA.Common.Azure, AddS3FileStorage from
            // MMCA.Common.Aws, AddGoogleCloudStorage from MMCA.Common.Gcp). Image normalization is the
            // application's own concern: decoding needs a native image library, which every consumer
            // of this package would otherwise carry.
            services.TryAddTransient<IFileStorageService, NullFileStorageService>();

            return services;
        }

        /// <summary>
        /// Registers an additional assembly containing EF Core entity type configurations for discovery
        /// by <see cref="DefaultEntityConfigurationAssemblyProvider"/>. Use this when configurations reside in
        /// assemblies not automatically discovered (e.g., Common.Infrastructure feature modules).
        /// </summary>
        /// <param name="assembly">The assembly containing entity type configurations.</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddEntityConfigurationAssembly(Assembly assembly)
        {
            services.Configure<EntityConfigurationOptions>(o =>
            {
                if (!o.AdditionalAssemblies.Contains(assembly))
                {
                    o.AdditionalAssemblies.Add(assembly);
                }
            });
            return services;
        }

        /// <summary>
        /// Opts this host into strongly typed identifiers (ADR-115). Scans
        /// <paramref name="identifierAssemblies"/> for every
        /// <c>IStronglyTypedId&lt;TSelf, TValue&gt;</c> implementation and does two things with the
        /// result: registers a <see cref="StronglyTypedIdRegistry"/> singleton, which
        /// <c>ApplicationDbContext.ConfigureConventions</c> turns into a pre-convention EF mapping so
        /// every wrapped property persists as its primitive on every engine, and registers a
        /// <see cref="System.ComponentModel.TypeConverter"/> per identifier so MVC binds
        /// <c>GET /orders/42</c> and <c>?filters[Id].value=42</c> against a wrapped column.
        /// <para>
        /// Calling it is the whole opt-in. A host that does not call it keeps the primitive
        /// identifier aliases (ADR-048/ADR-085) and nothing in the framework changes shape.
        /// </para>
        /// </summary>
        /// <param name="identifierAssemblies">The assemblies declaring the wrapper structs (typically each module's Shared assembly).</param>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddStronglyTypedIds(params Assembly[] identifierAssemblies)
        {
            ArgumentNullException.ThrowIfNull(identifierAssemblies);

            var registry = new StronglyTypedIdRegistry(identifierAssemblies);

            foreach (var identifierType in registry.IdentifierTypes)
                StronglyTypedIdTypeConverters.Register(identifierType);

            services.TryAddSingleton(registry);

            return services;
        }
    }

    /// <summary>
    /// Registers <see cref="IRawSqlQueryExecutor"/> only when the host's default source, the one the
    /// executor runs every statement on, is on an engine that can run raw SQL (a relational one). A
    /// Cosmos-default host gets no registration, so a service that injects the executor there fails
    /// at resolution rather than on its first statement (at container build in Development, where
    /// the default host validates the container; on first resolution elsewhere).
    /// </summary>
    /// <param name="services">The collection being configured.</param>
    /// <param name="configuration">Application configuration carrying the <c>ConnectionStrings</c> section.</param>
    /// <param name="dataSources">The named data sources already bound from the same configuration.</param>
    internal static void AddRawSqlQueryExecutor(
        IServiceCollection services,
        IConfiguration configuration,
        DataSourcesSettings dataSources)
    {
        var connectionStrings = configuration.GetSection(ConnectionStringSettings.SectionName).Get<ConnectionStringSettings>()
            ?? new ConnectionStringSettings();
        var defaultEngine = DataSourceResolver.ResolveFrameworkDefaultEngine(connectionStrings, dataSources);

        if (DataSourceEngines.For(defaultEngine).Capabilities.IsRelational)
        {
            services.TryAddScoped<IRawSqlQueryExecutor, EFRawSqlQueryExecutor>();
        }
    }
}
