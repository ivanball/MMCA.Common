using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.AI.Chat;
using MMCA.Common.AI.Guardrails;
using MMCA.Common.AI.Observability;
using MMCA.Common.AI.Providers;

namespace MMCA.Common.AI;

/// <summary>
/// The single composition entry point for the governed chat client.
/// <para>
/// <b>What it registers.</b> When <c>Ai:Enabled</c> is true, one <c>IChatClient</c> built as a
/// pipeline, outermost first:
/// </para>
/// <code>
/// BoundedChatClient            -- what the call is allowed to do (tokens, timeout, tools, input size, model)
///   GuardrailChatClient        -- optional: only when an IChatGuardrail or IChatRequestRedactor is registered
///     UsageRecordingChatClient -- what the call cost and how long it took
///       DistributedCaching     -- optional: Ai:EnableCache AND a registered IDistributedCache
///         OpenTelemetry        -- traces under the MMCA.Common.AI source
///           PromptTagging      -- the prompt identity as attributes on that trace
///             Logging          -- Development only: it writes whole prompts and responses at Trace
///               provider client -- whichever IAiProviderFactory matches Ai:Provider
/// </code>
/// <para>
/// The order is the point. Bounds are outermost so nothing downstream can be asked to do something
/// the configuration forbids, and so a rejected call is rejected before it is logged or cached.
/// Guardrails sit just inside the bounds and outside usage recording: a blocked request never
/// reaches the provider, so it has no cost to record. Usage recording sits inside them, which does
/// mean a cache HIT records the usage of the cached response: that is deliberate, and reads as
/// "what this call would have cost" rather than "what was billed" (the provider span is absent on a
/// hit, so the two are distinguishable). Prompt tagging sits just inside the OpenTelemetry layer so
/// the activity it decorates is that layer's own <c>gen_ai</c> span.
/// </para>
/// <para>
/// The guardrail layer is added ONLY when the host registered at least one
/// <see cref="Chat.IChatGuardrail"/> or one <see cref="Guardrails.IChatRequestRedactor"/>, so an
/// application that adopts neither keeps the chain it had, down to the type the container hands
/// back. Registering no prompt-injection defense (a guardrail or redactor marked
/// <see cref="Guardrails.IPromptInjectionGuardrail"/>) is itself a startup failure while
/// <see cref="AiSettings.RequireGuardrail"/> is true (its default), and
/// <c>AddContentPolicyGuardrail(configuration)</c> is the one-line answer. Registering no redactor of
/// personal data (one marked <see cref="Guardrails.IPiiRedactor"/>) is another while
/// <see cref="AiSettings.RequirePiiRedaction"/> is true (its default), and
/// <c>AddPiiRedactionGuardrail()</c> answers it.
/// </para>
/// <para>
/// <b>Three registration-time refusals.</b> All are thrown here rather than left to the first
/// request, because a bound nobody reaches is not a bound: an application that ships without a
/// guardrail, without a personal-data redactor, or with tools enabled and no policy to gate them, should fail the deployment rather
/// than the tenth user.
/// </para>
/// <para>
/// <b>The provider is a registered factory, never a type this package names.</b> The
/// configuration overload resolves every <see cref="IAiProviderFactory"/> the host registered
/// (one per adapter package: <c>AddAnthropicAiProvider()</c>, <c>AddOpenAiProvider()</c>) and
/// selects the one whose <see cref="IAiProviderFactory.Name"/> matches <c>Ai:Provider</c>. That
/// match is validated at startup through the options pipeline, so a host naming a provider it
/// never registered fails at boot with the registered names in the message, not on a user's
/// first request.
/// </para>
/// <para>
/// <b>What it registers when disabled: settings only.</b> A host with <c>Ai:Enabled</c> false gets the
/// bound-and-validated <see cref="AiSettings"/> and no <c>IChatClient</c> at all, so consuming code
/// gates on <c>GetService&lt;IChatClient&gt;()</c> returning <see langword="null"/> rather than on a
/// flag. A feature that cannot resolve a client is off by construction, which is the behavior a
/// module wants when the key is missing in a given environment.
/// </para>
/// </summary>
[SuppressMessage(
    "Naming",
    "CA1708:Identifiers should differ by more than case",
    Justification = "False positive: with extension(T) blocks, CA1708 flags the compiler-generated grouping members as case-colliding. No user-visible identifier differs only by case.")]
public static class AiServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Binds <see cref="AiSettings"/> from the <c>Ai</c> configuration section and, when it is
        /// enabled, registers the governed <c>IChatClient</c> over the provider whose registered
        /// <see cref="IAiProviderFactory"/> matches <c>Ai:Provider</c>.
        /// </summary>
        /// <param name="configuration">The application configuration.</param>
        /// <returns>The same collection for chaining.</returns>
        public IServiceCollection AddMmcaChatClient(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(services);

            // Registered before the shared path so ValidateOnStart runs it with the data
            // annotations: an unknown or unregistered provider is a boot failure, not a first-call one.
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AiSettings>, AiProviderValidator>());

            return services.AddMmcaChatClient(configuration, CreateProviderChatClient);
        }

        /// <summary>
        /// The factory overload: same binding, same validation, same governance pipeline, with the
        /// innermost client supplied by the caller instead of a registered provider factory.
        /// </summary>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="providerFactory">Builds the innermost, ungoverned provider client.</param>
        /// <returns>The same collection for chaining.</returns>
        /// <remarks>
        /// This is the extension point a test uses to exercise the pipeline without a network, and
        /// the one a host with its own credential story plugs into. The configuration overload is
        /// nothing more than this one with the registered <see cref="IAiProviderFactory"/> as the
        /// factory. <c>Ai:Provider</c> is still required here (it names what the metrics fall back
        /// to when the client reports no provider of its own) but is not matched against anything.
        /// </remarks>
        public IServiceCollection AddMmcaChatClient(
            IConfiguration configuration,
            Func<IServiceProvider, IChatClient> providerFactory)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentNullException.ThrowIfNull(providerFactory);

            var section = configuration.GetSection(AiSettings.SectionName);

            services.AddOptions<AiSettings>()
                .Bind(section)
                .PostConfigure<IServiceProvider>((options, provider) =>
                    options.IsDevelopmentHost = provider.GetService<IHostEnvironment>()?.IsDevelopment() == true)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            var settings = section.Get<AiSettings>() ?? new AiSettings();
            if (!settings.Enabled)
            {
                return services;
            }

            // The descriptor checks (not resolves) are what keep the guardrail layer out of a host
            // that registered neither: adding an empty-loop client would change the type the
            // container hands back for every application that adopts none of this. They are also
            // what the registration-time refusals below read, so the answer is the same one the
            // pipeline is built from.
            var hasGuardrail = services.Any(descriptor => descriptor.ServiceType == typeof(IChatGuardrail));
            var hasRedactor = services.Any(descriptor => descriptor.ServiceType == typeof(IChatRequestRedactor));

            RefuseAnUngovernedHost(services, settings);

            services.AddMetrics();
            services.TryAddSingleton<AiUsageMeter>();

            // First registered is outermost (ChatClientBuilder applies its factories in reverse), so
            // this list reads exactly like the diagram in the type remarks.
            var builder = services
                .AddChatClient(providerFactory)
                .Use((inner, serviceProvider) => new BoundedChatClient(
                    inner,
                    serviceProvider.GetRequiredService<IOptions<AiSettings>>().Value,
                    serviceProvider.GetServices<IChatToolPolicy>()));

            if (hasGuardrail || hasRedactor)
            {
                builder = builder.Use((inner, serviceProvider) => new GuardrailChatClient(
                    inner,
                    serviceProvider.GetServices<IChatGuardrail>(),
                    serviceProvider.GetServices<IChatRequestRedactor>()));
            }

            builder = builder
                .Use((inner, serviceProvider) => new UsageRecordingChatClient(
                    inner,
                    serviceProvider.GetRequiredService<AiUsageMeter>(),
                    serviceProvider.GetRequiredService<IOptions<AiSettings>>().Value.Provider));

            // A cache the host never registered would make every call throw at resolve time, so the
            // opt-in needs both halves: the switch AND a store to write to.
            // The store is wrapped so every key carries this application's namespace: the response
            // cache keys on a hash of the request, so two applications on one Redis server sending
            // the same prompt would otherwise share one entry. The wrapper also gives every entry the
            // Ai:CacheTtl lifetime, because the caching client writes with no expiry at all.
            if (settings.EnableCache && services.Any(descriptor => descriptor.ServiceType == typeof(IDistributedCache)))
            {
                builder = builder.Use((inner, serviceProvider) => new DistributedCachingChatClient(
                    inner,
                    new NamespacedDistributedCache(
                        serviceProvider.GetRequiredService<IDistributedCache>(),
                        NamespacedDistributedCache.ResolvePrefix(
                            serviceProvider.GetService<IConfiguration>() ?? configuration,
                            serviceProvider.GetService<IHostEnvironment>()),
                        serviceProvider.GetRequiredService<IOptions<AiSettings>>().Value.CacheTtl)));
            }

            var enableSensitiveData = IsDevelopmentHost(services);

            builder = builder
                .UseOpenTelemetry(
                    sourceName: AiUsageMeter.MeterName,
                    configure: client => client.EnableSensitiveData = enableSensitiveData)
                .Use(inner => new PromptTaggingChatClient(inner));

            // The logging client writes whole messages and responses at Trace, so a log level lowered
            // in production would record user content; like sensitive telemetry, Development only.
            if (enableSensitiveData)
            {
                builder.UseLogging();
            }

            return services;
        }
    }

    /// <summary>
    /// Throws when an enabled host has switched something on without registering what governs it.
    /// </summary>
    /// <param name="services">The service collection being configured.</param>
    /// <param name="settings">The bound settings for this host.</param>
    /// <exception cref="InvalidOperationException">When a required extension point is missing.</exception>
    /// <remarks>
    /// At registration rather than on the first call, and with the fix in the message every time: a
    /// bound nobody reaches is not a bound, so the deployment fails instead of the tenth user. The
    /// guardrail requirement asks for a defense against prompt injection specifically, because that
    /// is the threat every model call shares; a PII redactor alone leaves it open. The redaction
    /// requirement is its own check for the mirror reason.
    /// </remarks>
    private static void RefuseAnUngovernedHost(
        IServiceCollection services,
        AiSettings settings)
    {
        if (settings.RequireGuardrail && !services.Any(IsGuardrailMarked<IPromptInjectionGuardrail>))
        {
            throw new InvalidOperationException(
                $"{AiSettings.SectionName}:{nameof(AiSettings.Enabled)} is true but this host registered no "
                + $"prompt-injection guardrail (an {nameof(IChatGuardrail)} or {nameof(IChatRequestRedactor)} "
                + $"whose implementation type is marked {nameof(IPromptInjectionGuardrail)}), so nothing stops "
                + "instructions smuggled into user content from reaching the model. Call "
                + "AddContentPolicyGuardrail(configuration) before AddMmcaChatClient for the one this framework "
                + $"ships, or mark your own injection defense with {nameof(IPromptInjectionGuardrail)}. "
                + "AddPiiRedactionGuardrail() alone does not satisfy this: it strips contact details, not "
                + "injected instructions. A host that deliberately wants none sets "
                + $"{AiSettings.SectionName}:{nameof(AiSettings.RequireGuardrail)} to false, which is a "
                + "reviewable line rather than an absence nobody can see.");
        }

        if (settings.RequirePiiRedaction && !services.Any(IsGuardrailMarked<IPiiRedactor>))
        {
            throw new InvalidOperationException(
                $"{AiSettings.SectionName}:{nameof(AiSettings.Enabled)} is true but this host registered nothing "
                + $"that redacts personal data (an {nameof(IChatRequestRedactor)} or {nameof(IChatGuardrail)} "
                + $"whose implementation type is marked {nameof(IPiiRedactor)}), so contact details in a prompt "
                + "reach the model provider. Call AddPiiRedactionGuardrail() before AddMmcaChatClient for the one "
                + $"this framework ships, or mark your own redactor with {nameof(IPiiRedactor)}. "
                + "AddContentPolicyGuardrail(configuration) alone does not satisfy this: it defends against "
                + "injected instructions, not exposed contact details. A host that deliberately wants none sets "
                + $"{AiSettings.SectionName}:{nameof(AiSettings.RequirePiiRedaction)} to false, which is a "
                + "reviewable line rather than an absence nobody can see.");
        }

        if (settings.AllowTools && !services.Any(descriptor => descriptor.ServiceType == typeof(IChatToolPolicy)))
        {
            throw new InvalidOperationException(
                $"{AiSettings.SectionName}:{nameof(AiSettings.AllowTools)} is true but this host registered no "
                + $"{nameof(IChatToolPolicy)}, so nothing decides which tools the model may be offered and every "
                + $"tool would be stripped. Register an {nameof(IChatToolPolicy)} before AddMmcaChatClient, or "
                + $"leave {AiSettings.SectionName}:{nameof(AiSettings.AllowTools)} false.");
        }
    }

    /// <summary>
    /// Answers whether a descriptor registers a guardrail of a given kind: an unkeyed
    /// <see cref="IChatGuardrail"/> or <see cref="IChatRequestRedactor"/> whose implementation type
    /// carries the marker.
    /// </summary>
    /// <typeparam name="TMarker">
    /// The marker interface: <see cref="IPromptInjectionGuardrail"/> or <see cref="IPiiRedactor"/>.
    /// </typeparam>
    /// <param name="descriptor">One registration from the collection being configured.</param>
    /// <returns><see langword="true"/> when the registration's implementation carries the marker.</returns>
    /// <remarks>
    /// Reads the descriptor rather than resolving it, like every other registration-time check here.
    /// The implementation type comes from the descriptor's type, its instance, or the return type of
    /// a typed factory (the same source the container's own <c>TryAddEnumerable</c> reads), so a
    /// factory typed only as the contract cannot be recognized and does not count.
    /// </remarks>
    private static bool IsGuardrailMarked<TMarker>(ServiceDescriptor descriptor)
    {
        var isGuardrailContract = descriptor.ServiceType == typeof(IChatGuardrail)
            || descriptor.ServiceType == typeof(IChatRequestRedactor);
        if (descriptor.IsKeyedService || !isGuardrailContract)
        {
            return false;
        }

        var implementationType = descriptor.ImplementationType
            ?? descriptor.ImplementationInstance?.GetType()
            ?? FactoryReturnType(descriptor.ImplementationFactory);

        return implementationType is not null && typeof(TMarker).IsAssignableFrom(implementationType);
    }

    private static Type? FactoryReturnType(Func<IServiceProvider, object>? factory) =>
        factory?.GetType() is { IsGenericType: true } factoryType ? factoryType.GenericTypeArguments[^1] : null;

    /// <summary>
    /// Builds the innermost provider client by resolving the registered
    /// <see cref="IAiProviderFactory"/> whose name matches <see cref="AiSettings.Provider"/>.
    /// </summary>
    /// <param name="serviceProvider">The resolved service provider.</param>
    /// <returns>An ungoverned provider client, which the caller then wraps.</returns>
    /// <remarks>
    /// <see cref="AiProviderValidator"/> has already refused a name with no factory at startup, so
    /// the throw here is a belt for the case where the options pipeline was bypassed.
    /// </remarks>
    private static IChatClient CreateProviderChatClient(IServiceProvider serviceProvider)
    {
        var settings = serviceProvider.GetRequiredService<IOptions<AiSettings>>().Value;
        var factories = serviceProvider.GetServices<IAiProviderFactory>().ToArray();

        var factory = AiProviderValidator.Match(factories, settings.Provider)
            ?? throw new InvalidOperationException(AiProviderValidator.DescribeMismatch(factories, settings.Provider));

        return factory.Create(settings, serviceProvider);
    }

    /// <summary>
    /// Answers whether this host is Development, by reading the environment instance the host
    /// builder already placed in the collection.
    /// </summary>
    /// <param name="services">The service collection being configured.</param>
    /// <returns><see langword="true"/> only when a Development environment is positively identified.</returns>
    /// <remarks>
    /// Fails CLOSED: an environment it cannot see reads as not-Development, so prompt and completion
    /// text never reach telemetry by accident. Mirrors the gate on
    /// <c>Persistence:EnableSensitiveDataLogging</c>, where the same rule keeps a debugging aid from
    /// becoming a production data leak.
    /// </remarks>
    private static bool IsDevelopmentHost(IServiceCollection services) =>
        services
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<IHostEnvironment>()
            .Any(environment => environment.IsDevelopment());
}
