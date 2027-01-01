using System.Diagnostics.CodeAnalysis;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Auth.SoftDeletedUsers;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Events;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Application.Services.Query;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Application.Users.UseCases.DeleteUser;
using MMCA.Common.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.Application;

/// <summary>
/// Registers common application-layer services, command/query handler decorators,
/// and optional profiling wrappers into the DI container.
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
        /// Registers core application services (event dispatcher and upcaster registry, navigation
        /// metadata and the default populator, query pipeline, the soft-deleted marker writer, the
        /// framework's request validators, the <see cref="AuthenticationValidators"/> bundle and the
        /// erasure's push-cleanup handler).
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddApplication()
        {
            services.TryAddSingleton<IDomainEventDispatcher, DomainEventDispatcher>();

            // Composed view of every AddEventUpcaster registration. Always registered: with no
            // upcasters it is an empty registry whose operations are identity, and both delivery paths
            // (this dispatcher and the broker-side UpcastingIntegrationEventConsumer) can then depend
            // on it unconditionally (ADR-090).
            services.TryAddSingleton<IEventUpcasterRegistry, EventUpcasterRegistry>();

            services.TryAddSingleton<INavigationMetadataProvider, NavigationMetadataProvider>();
            services.TryAddSingleton<IEntityQueryPipeline, EntityQueryPipeline>();

            // The default populator for every entity: a no-op, because a navigation EF Core can
            // include needs no manual loading. An open generic, so a module registers a closed
            // INavigationPopulator<TEntity> only for an entity with a cross-data-source navigation;
            // the container always prefers that closed registration over this one. The host-start
            // check (NavigationPopulatorStartupValidator) fails when a cross-source navigation is
            // left on this default.
            services.TryAdd(ServiceDescriptor.Scoped(typeof(INavigationPopulator<>), typeof(NullNavigationPopulator<>)));

            // A factory: a Development host validates type registrations at build, and a host that
            // issues no tokens (and never resolves this) must still start.
            services.TryAddScoped<ISoftDeletedUserMarkerWriter>(sp => new SoftDeletedUserMarkerWriter(
                sp.GetRequiredService<ICacheService>(), sp.GetRequiredService<ITokenService>(), sp.GetService<IAccountDatabaseTenant>()));
            services.TryAddScoped<UserAdministrationRules>();

            // Register validators defined in MMCA.Common.Application (e.g. LoginRequestValidator,
            // RefreshTokenRequestValidator). Module-level ScanModuleApplicationServices only scans the
            // module's own assembly, so common validators must be registered here.
            services.AddValidatorsFromAssemblyContaining<ClassReference>();

            // The bundle every AuthenticationServiceBase subclass takes, so an app registering its own
            // authentication service needs no registration of the bundle. A type registration, not a
            // factory: the container must keep choosing between the bundle's two constructors (the
            // longer one only when AddTwoFactorAuthentication registered an ITwoFactorAuthenticator).
            // Its dependencies (the validators above, ILoggerFactory) are ones a host validating at
            // build already needs for the dispatcher. TryAdd: an app that registered the bundle first
            // keeps its own, and an app's later TryAddScoped of it does nothing.
            services.TryAddScoped<AuthenticationValidators>();
            // Tenant-scoped cache eviction for code outside the command pipeline (consumers, jobs).
            services.TryAddScoped<Interfaces.IEntityCacheInvalidator, UseCases.Decorators.EntityCacheInvalidator>();

            // The erasure's durable push-installation cleanup (ADR-044, ADR-114). Registered here, ahead
            // of the decorators, so a host that schedules it through DeleteUserHandlerBase needs no
            // registration of its own and the processor finds a decorated handler for the row.
            services.TryAddScoped<ICommandHandler<DeleteUserPushInstallationsInternalCommand, Result>, DeleteUserPushInstallationsInternalCommandHandler>();

            return services;
        }

        /// <summary>
        /// Registers command and query handler decorators. Must be called AFTER all modules have
        /// registered their concrete handlers, because decoration wraps the registrations that exist
        /// when it runs.
        /// <para>
        /// <b>Listed in execution order.</b> Each pipeline below is written outermost first, exactly
        /// as a request travels through it; the decorations are applied innermost first internally,
        /// because each one wraps the previous.
        /// </para>
        /// <para>
        /// <b>Command pipeline (nesting from outermost to innermost):</b>
        /// <code>
        ///   ViewAsCommandDecorator                     &lt;- outermost: short-circuits with Forbidden for a view-as caller (ADR-137)
        ///     -> FeatureGateCommandDecorator            &lt;- short-circuits if feature flag disabled
        ///       -> AuthorizationCommandDecorator        &lt;- short-circuits with Forbidden (if IRequiresPermission)
        ///         -> LoggingCommandDecorator            &lt;- logs start/end, captures the duration of everything inside it
        ///           -> CachingCommandDecorator          &lt;- invalidates cache AFTER transaction commits (only with AddQueryCaching)
        ///             -> ValidatingCommandDecorator     &lt;- short-circuits with Result.Failure on validation errors
        ///               -> TimeoutCommandDecorator      &lt;- applies the command's own budget (if IHasTimeout)
        ///                 -> TransactionalCommandDecorator &lt;- wraps handler in DB transaction (if ITransactional)
        ///                   -> ConcreteHandler          &lt;- the actual business logic
        /// </code>
        /// </para>
        /// <para>
        /// <b>Query pipeline (nesting from outermost to innermost):</b>
        /// <code>
        ///   FeatureGateQueryDecorator             ← outermost: short-circuits if feature flag disabled
        ///     → AuthorizationQueryDecorator        ← short-circuits with Forbidden (if IRequiresPermission)
        ///       → LoggingQueryDecorator            ← logs start/end, captures the duration of everything inside it
        ///         → CachingQueryDecorator          ← caches results (if IQueryCacheable; only with AddQueryCaching)
        ///           → ValidatingQueryDecorator     ← short-circuits with Result.Failure on validation errors
        ///             → TimeoutQueryDecorator      ← innermost: applies the query's own budget (if IHasTimeout)
        ///               → ConcreteHandler          ← the actual query logic
        /// </code>
        /// </para>
        /// <para>
        /// <b>Design rationale:</b>
        /// <list type="bullet">
        /// <item>Feature gating is outermost on queries, and on commands sits directly inside the view-as
        /// guard (which refuses every command for a read-only view-as caller), so disabled features are
        /// rejected immediately: no authorization, logging, caching, validation, or transaction work. It also
        /// sits outside authorization deliberately: a feature that is off must answer the same way
        /// for every caller rather than leaking which permission guards it.</item>
        /// <item>Authorization sits directly inside feature gating and outside caching, so a denied
        /// request neither reads nor populates the cache: a cache lookup ahead of the permission
        /// check would serve another caller's rows to a principal not allowed to run the query.</item>
        /// <item>Logging sits inside feature gating so it only measures enabled feature executions.</item>
        /// <item>Validation sits outside the transaction boundary so invalid commands never start
        /// a database transaction — saving resources on malformed requests. On the query side it sits
        /// INSIDE caching for a deliberate reason: a cached entry can only exist because the same
        /// query already passed validation when that entry was first produced, so re-validating on a
        /// cache hit spends work to reach a conclusion already reached.</item>
        /// <item>Cache invalidation sits outside validation: a failure result leaves the cache intact,
        /// and an exception still evicts, because the write may have committed before it.</item>
        /// <item>The timeout budget sits inside validation and outside the transaction, so it covers
        /// the database work that actually hangs, does not charge the caller for validation, and
        /// cancels the transaction instead of leaving it open. On the query side it is innermost, so
        /// a cache hit is served without starting a budget at all.</item>
        /// <item>On business failure (<see cref="Result"/>.<c>IsFailure</c>), the transaction is rolled
        /// back (atomicity over partial persistence) and cache invalidation is skipped.</item>
        /// <item>On exception, the transaction rolls back and the exception propagates through every
        /// decorator, except the request's own timeout expiring, which the Timeout decorator turns
        /// into a <c>Request.TimedOut</c> failure result.</item>
        /// </list>
        /// </para>
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddApplicationDecorators()
        {
            ThrowIfPipelineSealed(services, nameof(AddApplicationDecorators));

            // The two authorization decorators below are registered unconditionally and take an
            // IPermissionRegistry, so the pipeline cannot activate at all without one. TryAdd, and
            // registered here rather than in AddApplication(), so a host that declared its grants
            // (AddAuthorizationPolicies / AddPermissions, both of which run before this call) keeps
            // its own registry, and a host with no permission model still resolves every handler.
            services.TryAddSingleton<IPermissionRegistry, UnconfiguredPermissionRegistry>();

            // The catalog half of the same fallback, so an administration surface mounted on a host
            // with no permission model renders an empty list instead of failing to activate. TryAdd
            // again: AddAuthorizationPolicies / AddPermissions register the real catalog, which is
            // the very registry they built.
            services.TryAddSingleton<IPermissionCatalog, UnconfiguredPermissionRegistry>();

            // The caching pair is a host opt-in (AddQueryCaching, ADR-026). Absent, it is left out of
            // both lists and every other position is unchanged; present, it sits exactly where ADR-014
            // puts it.
            var caching = IsQueryCachingEnabled(services);

            // Command pipeline, outermost first.
            DecorateInExecutionOrder(services, typeof(ICommandHandler<,>),
            [
                typeof(ViewAsCommandDecorator<,>),          // a view-as caller is read-only (ADR-137)
                typeof(FeatureGateCommandDecorator<,>),     // feature flag check
                typeof(AuthorizationCommandDecorator<,>),   // permission check
                typeof(LoggingCommandDecorator<,>),         // logging
                .. caching ? [typeof(CachingCommandDecorator<,>)] : Type.EmptyTypes, // cache invalidation (opt-in)
                typeof(ValidatingCommandDecorator<,>),      // validates before the budget and transaction
                typeof(TimeoutCommandDecorator<,>),         // per-command execution budget
                typeof(TransactionalCommandDecorator<,>),   // innermost: wraps the concrete handler
            ]);

            // Query pipeline, outermost first.
            DecorateInExecutionOrder(services, typeof(IQueryHandler<,>),
            [
                typeof(FeatureGateQueryDecorator<,>),       // feature flag check
                typeof(AuthorizationQueryDecorator<,>),     // permission check
                typeof(LoggingQueryDecorator<,>),           // logging
                .. caching ? [typeof(CachingQueryDecorator<,>)] : Type.EmptyTypes, // caching (opt-in)
                typeof(ValidatingQueryDecorator<,>),        // validates after the cache lookup, before the budget
                typeof(TimeoutQueryDecorator<,>),           // innermost: per-query execution budget
            ]);

            SealPipeline(services);

            return services;
        }

        /// <summary>
        /// Opts this host into the CQRS query cache (ADR-026): <c>AddApplicationDecorators()</c> then
        /// adds the caching decorator pair at its ADR-014 position (<c>CachingCommandDecorator</c>
        /// between Logging and Validating on commands, <c>CachingQueryDecorator</c> between Logging and
        /// Validating on queries).
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        /// <exception cref="InvalidOperationException">
        /// The decorator pipeline on this collection is already closed, so the opt-in could no longer
        /// take effect.
        /// </exception>
        /// <remarks>
        /// <para>
        /// Off by default. Without it <see cref="UseCases.Markers.IQueryCacheable"/> and
        /// <see cref="UseCases.Markers.ICacheInvalidating"/> are inert markers: no query is served
        /// from or written to the cache, and no command evicts a prefix, so a host that never caches
        /// query results does not pay a prefix-generation bump and a delayed re-eviction on every
        /// write against keys nothing populates.
        /// </para>
        /// <para>
        /// It is a flag that <c>AddApplicationDecorators()</c> reads, so it must run before that call:
        /// before <c>AddMmcaApplicationPipeline(...)</c>, or inside its configure callback
        /// (<c>pipeline.Register(s =&gt; s.AddQueryCaching())</c>). The cache itself
        /// (<see cref="Interfaces.ICacheService"/>) is registered separately, by Infrastructure's
        /// <c>AddCaching</c>.
        /// </para>
        /// </remarks>
        public IServiceCollection AddQueryCaching()
        {
            ThrowIfPipelineSealed(services, nameof(AddQueryCaching));

            services.TryAddSingleton(new QueryCachingOptIn());

            return services;
        }

        /// <summary>
        /// Runs the framework's whole application-layer registration sequence in the one order that
        /// works, and then closes the pipeline so a later handler registration cannot slip in behind
        /// the decorators unnoticed.
        /// </summary>
        /// <param name="configure">
        /// Registers this host's handlers. Everything that puts an
        /// <see cref="UseCases.Contracts.ICommandHandler{TCommand, TResult}"/> or
        /// <see cref="UseCases.Contracts.IQueryHandler{TQuery, TResult}"/> into the container belongs here:
        /// module assembly scans, a <see cref="Modules.ModuleLoader"/> run, cross-service client
        /// registrations that replace a handler's dependencies, broker wiring. May be
        /// <see langword="null"/> for a host with no modules.
        /// </param>
        /// <returns>The service collection for chaining.</returns>
        /// <exception cref="InvalidOperationException">
        /// The decorator pipeline on this collection is already closed.
        /// </exception>
        /// <remarks>
        /// <para>
        /// Equivalent to writing, by hand and in this exact order:
        /// <c>AddApplication()</c>, then every module scan, then <c>AddApplicationDecorators()</c>.
        /// That last-ness is the load-bearing part: decoration can only wrap registrations that
        /// already exist, so a handler registered after the decorators runs
        /// completely unwrapped (no feature gate, no authorization, no validation, no transaction)
        /// and nothing fails at startup to say so.
        /// </para>
        /// <para>
        /// Registrations that are not handlers (infrastructure, API, telemetry, options) can stay
        /// outside this call: their order relative to the decorators does not matter.
        /// </para>
        /// <example>
        /// <code>
        /// services.AddMmcaApplicationPipeline(pipeline => pipeline
        ///     .ScanModule&lt;TicketsClassReference&gt;()
        ///     .Register(s => moduleLoader.DiscoverAndRegister(
        ///         s, configuration, appSettings, moduleSettings, moduleAssemblies)));
        /// </code>
        /// </example>
        /// </remarks>
        public IServiceCollection AddMmcaApplicationPipeline(Action<MmcaApplicationPipelineBuilder>? configure = null)
        {
            ThrowIfPipelineSealed(services, nameof(AddMmcaApplicationPipeline));

            services.AddApplication();

            configure?.Invoke(new MmcaApplicationPipelineBuilder(services));

            return services.AddApplicationDecorators();
        }

        /// <summary>
        /// Asserts that every registered command and query handler is wrapped by the decorator
        /// pipeline, throwing an <see cref="InvalidOperationException"/> naming each one that is not.
        /// Never called automatically: this is the hook an architecture fitness test calls after
        /// running the host's own registration sequence.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The pipeline was never closed by <c>AddApplicationDecorators()</c>, or at least one handler
        /// registration is still the bare concrete handler.
        /// </exception>
        /// <remarks>
        /// <para>
        /// The check is registration-shape only: it inspects <see cref="ServiceDescriptor"/> entries
        /// and never builds a service provider, so a fitness test does not have to register a test
        /// double for every decorator dependency to run it.
        /// </para>
        /// <para>
        /// <b>What "wrapped" means concretely.</b> A module scan registers a handler by implementation
        /// type. Decoration then rewrites that entry into a factory over a private keyed copy of the
        /// original, so the surviving non-keyed descriptor for a decorated handler has no
        /// implementation type at all. An implementation type (or instance) still sitting on the
        /// effective registration is therefore proof that nothing ever wrapped it. An OPEN generic
        /// handler registration (<c>AddScoped(typeof(ICommandHandler&lt;,&gt;), ...)</c>) can never be
        /// wrapped, because the container has no open generic factories, so it is reported too.
        /// </para>
        /// </remarks>
        public void VerifyDecoratorPipeline()
        {
            if (!IsPipelineSealed(services))
            {
                throw new InvalidOperationException(
                    "The MMCA decorator pipeline was never closed: AddApplicationDecorators() (or AddMmcaApplicationPipeline) "
                    + "has not run on this service collection, so no command or query handler is wrapped by the ADR-014 pipeline.");
            }

            // Last registration wins in Microsoft.Extensions.DependencyInjection, so the effective
            // descriptor per handler service type is the last non-keyed one.
            var effective = new Dictionary<Type, ServiceDescriptor>();

            foreach (var descriptor in services)
            {
                if (descriptor.IsKeyedService || !descriptor.ServiceType.IsGenericType)
                    continue;

                var definition = descriptor.ServiceType.GetGenericTypeDefinition();

                if (definition == typeof(ICommandHandler<,>) || definition == typeof(IQueryHandler<,>))
                    effective[descriptor.ServiceType] = descriptor;
            }

            var undecorated = effective
                .Where(entry => entry.Value.ImplementationFactory is null)
                .Select(entry => FormatUndecorated(entry.Key, entry.Value))
                .Order(StringComparer.Ordinal)
                .ToList();

            if (undecorated.Count > 0)
            {
                throw new InvalidOperationException(
                    "These command/query handler registrations are not wrapped by the ADR-014 decorator pipeline, so they run "
                    + "with no feature gate, authorization, logging, caching, validation, timeout or transaction. They were "
                    + "almost certainly registered AFTER AddApplicationDecorators():"
                    + Environment.NewLine
                    + string.Join(Environment.NewLine, undecorated.Select(line => "  - " + line)));
            }
        }
    }

    /// <summary>
    /// Registered by <c>AddApplicationDecorators()</c> to record that the decorator pipeline has been
    /// closed on a given service collection. Private so it can never be resolved or depended on: its
    /// only job is to be present.
    /// </summary>
    private sealed class DecoratorPipelineSeal;

    /// <summary>
    /// Registered by <c>AddQueryCaching()</c> to record the host's opt-in to the caching decorator
    /// pair; read by <c>AddApplicationDecorators()</c>. Private for the same reason as the seal.
    /// </summary>
    private sealed class QueryCachingOptIn;

    private static bool IsQueryCachingEnabled(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(QueryCachingOptIn))
                return true;
        }

        return false;
    }

    private static bool IsPipelineSealed(IServiceCollection services)
    {
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(DecoratorPipelineSeal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Applies a decorator pipeline written outermost first: the innermost decorator is applied
    /// first, because each decoration wraps the registration as it stands, so the last one applied
    /// is the outermost at runtime.
    /// </summary>
    private static void DecorateInExecutionOrder(IServiceCollection services, Type handlerType, Type[] outermostFirst)
    {
        for (var index = outermostFirst.Length - 1; index >= 0; index--)
        {
            services.TryDecorateWith(handlerType, outermostFirst[index]);
        }
    }

    private static void SealPipeline(IServiceCollection services) =>
        services.TryAddSingleton(new DecoratorPipelineSeal());

    internal static void ThrowIfPipelineSealed(IServiceCollection services, string callerName)
    {
        if (IsPipelineSealed(services))
        {
            throw new InvalidOperationException(
                $"'{callerName}' was called after AddApplicationDecorators() already closed the decorator pipeline on this "
                + "service collection. Decoration only wraps registrations that already exist, so anything "
                + "registered now would run completely undecorated. Move this call before AddApplicationDecorators(), or "
                + "compose the whole sequence with AddMmcaApplicationPipeline(...).");
        }
    }

    private static string FormatUndecorated(Type serviceType, ServiceDescriptor descriptor)
    {
        var arguments = serviceType.GetGenericArguments();
        var kind = serviceType.GetGenericTypeDefinition() == typeof(ICommandHandler<,>)
            ? "ICommandHandler"
            : "IQueryHandler";

        var implementation = descriptor.ImplementationType?.Name
            ?? (descriptor.ImplementationInstance is null ? "<unknown>" : descriptor.ImplementationInstance.GetType().Name);

        return $"{kind}<{arguments[0].Name}, {arguments[1].Name}> -> {implementation}";
    }
}
