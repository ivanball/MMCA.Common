using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Administration;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Scheduling;

namespace MMCA.Common.Infrastructure;

public static partial class DependencyInjection
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Enables the recurring job scheduler: binds the <c>Scheduler</c> settings section and
        /// registers the background runner that executes registered
        /// <see cref="IScheduledJob"/>s on their cron schedules.
        /// </summary>
        /// <param name="configuration">Application configuration for binding the <c>Scheduler</c> section.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// <para>
        /// Call this <b>once</b> per host, and <c>AddScheduledJob&lt;TJob&gt;</c> any number of
        /// times. The two are order-free: a module may register its jobs before the host enables the
        /// scheduler, or after. Calling this more than once is harmless, since the runner is
        /// registered through <c>TryAddEnumerable</c> and would otherwise run twice in one process.
        /// </para>
        /// <para>
        /// Registering the scheduler is not the same as turning it on. The runner and the
        /// <c>ScheduledJobs</c> table both stay inert until <c>Scheduler:Enabled</c> is true, so a
        /// host can ship the registration and enable it per environment.
        /// </para>
        /// </remarks>
        public IServiceCollection AddScheduledJobs(IConfiguration configuration)
        {
            services.AddOptions<SchedulerSettings>()
                .Bind(configuration.GetSection(SchedulerSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // TryAddEnumerable (what AddHostedService also does): a plain Add would append a descriptor
            // per call, so a host (or two modules) calling this twice would run two runners in one
            // process, and both would race for the same job rows.
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, Scheduling.ScheduledJobRunner>());

            // The job table's model contributor (ADR-148): inert until Scheduler:Enabled, and then only
            // on the Default source (jobs are host-scoped).
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IModelContributor, ScheduledJobModelContributor>());

            return services;
        }

        /// <summary>
        /// Gives one internal command a lane of its own: its rows are drained by a separate background
        /// loop, one at a time and oldest first, and the shared loop skips them. Use it for a command that
        /// is queued in bulk (one mail per invitee), so the burst does not hold up every command
        /// scheduled after it.
        /// </summary>
        /// <typeparam name="TCommand">The internal command the lane drains.</typeparam>
        /// <param name="configuration">Application configuration, read for <c>InternalCommands:Enabled</c>.</param>
        /// <param name="laneName">The lane's name, unique in the host; it tags the lane's metrics and logs.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// Rows run, retry and dead-letter exactly as in the shared loop, on the same
        /// <c>InternalCommands</c> settings. Nothing is registered when this host drains no queue
        /// (<c>InternalCommands:Enabled</c> false), or when the command already has a lane.
        /// </remarks>
        /// <exception cref="ArgumentException">Another command already has a lane of this name.</exception>
        public IServiceCollection AddInternalCommandLane<TCommand>(IConfiguration configuration, string laneName)
            where TCommand : class, IInternalCommand
        {
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentException.ThrowIfNullOrWhiteSpace(laneName);

            var commandType = InternalCommandNameResolver.GetStorageName(typeof(TCommand));
            new InternalCommandLaneOwnership(laneName, commandType).Register(
                services,
                configuration,
                provider => new InternalCommandLane(
                    laneName,
                    commandType,
                    ReceiverCooldown: TimeSpan.Zero,
                    ReceiverKey: static _ => null,
                    MaxConcurrency: 1,
                    // A row that has not started when the batch's lease runs out may be claimed elsewhere.
                    BatchStartBudget: TimeSpan.FromSeconds(
                        provider.GetRequiredService<IOptions<InternalCommandsSettings>>().Value.LeaseSeconds)));

            return services;
        }

        /// <summary>
        /// Registers one <see cref="IScheduledJob"/> implementation with the scheduler.
        /// </summary>
        /// <typeparam name="TJob">The job implementation.</typeparam>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// <para>
        /// Jobs accumulate: each module calls this for the jobs it owns and every registration is
        /// added to the same <c>IEnumerable&lt;IScheduledJob&gt;</c>, exactly like the permission
        /// registry's accumulate-across-modules idiom. Registration order does not matter, and the
        /// same type registered twice is added once.
        /// </para>
        /// <para>
        /// The job is <b>scoped</b>: the runner resolves it in a fresh scope per execution, so it may
        /// take scoped dependencies (unit of work, repositories, handlers) and must hold no state
        /// between runs. The concrete type is registered too, so a host can resolve it directly (a
        /// test, or an admin endpoint that triggers the job on demand).
        /// </para>
        /// </remarks>
        public IServiceCollection AddScheduledJob<TJob>()
            where TJob : class, IScheduledJob
        {
            services.TryAddScoped<TJob>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IScheduledJob, TJob>());
            return services;
        }

        /// <summary>
        /// Enables the entity change-history trail: binds the <c>AuditTrail</c> settings section,
        /// registers the interceptor that records changes to <c>IAuditedEntity</c> entities, the read
        /// surface (<see cref="IAuditTrailReader"/>), and the retention job.
        /// </summary>
        /// <param name="configuration">Application configuration for binding the <c>AuditTrail</c> section.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// <para>
        /// Call this once per host. Registering the trail is not the same as turning it on: the
        /// interceptor and the <c>AuditTrailEntries</c> table both stay inert until
        /// <c>AuditTrail:Enabled</c> is true, so a host can ship the registration and enable it per
        /// environment. A host that never calls this gets no trail table and an unchanged save
        /// pipeline, because <c>ApplicationDbContext</c> resolves the interceptor with
        /// <c>GetService</c> and finds nothing. Setting <c>AuditTrail:Enabled</c> without this call
        /// therefore fails startup (the <c>AddInfrastructure</c> startup tripwire), naming this call.
        /// </para>
        /// <para>
        /// <b>Retention needs the scheduler.</b> This registers <c>AuditTrailCleanupJob</c>, but a
        /// job only runs when the host ALSO calls <c>AddScheduledJobs(configuration)</c> and sets
        /// <c>Scheduler:Enabled</c>. Without the scheduler the trail still records every change and
        /// nothing is ever purged: pruning the table is then the operator's job, and
        /// <c>AuditTrail:RetentionDays</c> is inert. The same job deletes view-as grants past
        /// <c>ViewAs:RetentionDays</c>, with the trail on or off.
        /// </para>
        /// <para>
        /// Marking entities is the other half: an entity records nothing until it carries
        /// <c>IAuditedEntity</c>. That is deliberate, and it is where the write volume is decided.
        /// </para>
        /// </remarks>
        public IServiceCollection AddAuditTrail(IConfiguration configuration)
        {
            services.AddOptions<AuditTrailSettings>()
                .Bind(configuration.GetSection(AuditTrailSettings.SectionName))
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // Singleton for the same reason as the other save interceptors: stateless, with any
            // per-save state held in a ConditionalWeakTable keyed by context.
            services.TryAddSingleton<Persistence.AuditTrail.AuditTrailSaveChangesInterceptor>();

            // The trail table's model contributor (ADR-148): inert until AuditTrail:Enabled, and then
            // on every relational source, beside the rows it records.
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IModelContributor, AuditTrailModelContributor>());

            services.TryAddScoped<IAuditTrailReader, Persistence.AuditTrail.AuditTrailReader>();

            // The framework's own scheduled job. Registering it here rather than in AddScheduledJobs
            // keeps the two features independent: the trail can be enabled without the scheduler, and
            // the scheduler without the trail.
            services.TryAddScoped<Persistence.AuditTrail.ViewAsGrantRetention>();
            services.AddScheduledJob<Persistence.AuditTrail.AuditTrailCleanupJob>();

            return services;
        }
    }

    /// <summary>
    /// Registers the hold on background work: the default <see cref="IBackgroundWorkHold"/> over the
    /// <c>BackgroundWork</c> section, which holds nothing while the section is absent, and the notice
    /// that keeps a hold from being forgotten. An application's own hold wins, registered before
    /// (<c>TryAdd</c>) or after (the last registration is resolved).
    /// </summary>
    /// <remarks>
    /// Called by <c>AddInfrastructure</c> and by <c>AddBrokerMessaging</c>, so a host that wires only
    /// the broker can hold its receiver too. The second call registers nothing: binding the section
    /// twice would list every allowed command twice.
    /// </remarks>
    /// <param name="services">The collection being configured.</param>
    /// <param name="configuration">Application configuration for binding the section.</param>
    private static void AddBackgroundWorkHold(IServiceCollection services, IConfiguration configuration)
    {
        if (services.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(BackgroundWorkHoldNoticeService)))
        {
            return;
        }

        // An unknown key fails the start as an unknown value does: "Hold" for "Held" must not read as
        // no hold.
        services.AddOptions<BackgroundWorkSettings>()
            .Bind(configuration.GetSection(BackgroundWorkSettings.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(
                settings => (settings.Held & ~BackgroundWorkKinds.All) == BackgroundWorkKinds.None,
                "BackgroundWork:Held names an unknown kind. Use None, Outbox, Receivers, InternalCommands, ScheduledJobs, Sweeps or All, separated by commas.")
            .ValidateOnStart();

        services.TryAddSingleton<IBackgroundWorkHold, ConfiguredBackgroundWorkHold>();
        services.AddHostedService<BackgroundWorkHoldNoticeService>();
    }

    /// <summary>
    /// Registers the internal-command job queue: settings, the scheduler, the operator surface,
    /// and (when <c>InternalCommands:Enabled</c>) the processor and its retention sweep.
    /// </summary>
    /// <remarks>
    /// The posture mirrors the outbox deliberately. The <c>InternalCommands</c> table is mapped
    /// into every relational source unconditionally, so the flag never implies a migration; it
    /// only decides whether THIS host drains the queue. A host with the flag off still writes
    /// rows through <c>IInternalCommandScheduler</c>, and a startup notice says so once.
    /// </remarks>
    /// <param name="services">The collection being configured.</param>
    /// <param name="configuration">Application configuration for binding the section.</param>
    private static void AddInternalCommands(IServiceCollection services, IConfiguration configuration)
    {
        // Origin signing (STRIDE-S-001/T-001), here because every AddInfrastructure host runs this:
        // the outbox and internal-command rows a save adds are signed, and verified before restore.
        Messaging.OriginSigning.OriginSigningRegistration.AddOriginSigning(services, configuration);

        // Here for the same reason: every background service of the framework asks the hold.
        AddBackgroundWorkHold(services, configuration);

        services.AddOptions<Persistence.InternalCommands.Administration.InternalCommandsSettings>()
            .Bind(configuration.GetSection(
                Persistence.InternalCommands.Administration.InternalCommandsSettings.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.TryAddSingleton<
            Persistence.InternalCommands.Processing.IInternalCommandSignal,
            Persistence.InternalCommands.Processing.InternalCommandSignal>();

        // Scoped: the row is written on the SAME context factory the calling handler's
        // repositories use, which is what makes scheduling atomic with the aggregate change.
        services.TryAddScoped<Persistence.InternalCommands.InternalCommandOriginCapture>();
        services.TryAddScoped<Application.InternalCommands.IInternalCommandScheduler,
            Persistence.InternalCommands.InternalCommandScheduler>();

        // Operator surface over the same queue tables: count, list, requeue and purge. Scoped,
        // because it creates one child scope per data source it visits and holds no state.
        services.TryAddScoped<Application.InternalCommands.IInternalCommandAdministration,
            Persistence.InternalCommands.Administration.InternalCommandAdministration>();

        var internalCommandSettings = configuration
            .GetSection(Persistence.InternalCommands.Administration.InternalCommandsSettings.SectionName)
            .Get<Persistence.InternalCommands.Administration.InternalCommandsSettings>()
            ?? new Persistence.InternalCommands.Administration.InternalCommandsSettings();

        if (internalCommandSettings.Enabled)
        {
            Messaging.OriginSigning.OriginSigningRegistration.AddOriginSigningNotice(services);
            services.AddHostedService<Persistence.InternalCommands.Processing.InternalCommandProcessor>();
            services.AddHostedService<Persistence.InternalCommands.Administration.InternalCommandCleanupService>();
        }
        else
        {
            services.AddHostedService<
                Persistence.InternalCommands.Administration.InternalCommandsDisabledNoticeService>();
        }
    }
}
