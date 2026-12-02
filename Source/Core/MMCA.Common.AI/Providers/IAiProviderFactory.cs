using Microsoft.Extensions.AI;

namespace MMCA.Common.AI.Providers;

/// <summary>
/// Builds the innermost, ungoverned <see cref="IChatClient"/> for one language-model provider.
/// <para>
/// This is the whole provider boundary. The governance pipeline (bounds, guardrails, usage
/// metering, telemetry) never sees a vendor type; it wraps whatever client the factory whose
/// <see cref="Name"/> matches <see cref="AiSettings.Provider"/> hands back. Each adapter package
/// (<c>MMCA.Common.AI.Anthropic</c>, <c>MMCA.Common.AI.OpenAI</c>) ships exactly one implementation
/// and one registration method, so swapping the provider is a package reference, a registration
/// call and a configuration value, with nothing else in the host changing.
/// </para>
/// <para>
/// A host with a credential story no adapter covers bypasses this contract through the factory
/// overload of <c>AddMmcaChatClient</c> instead; the pipeline is the same either way.
/// </para>
/// </summary>
public interface IAiProviderFactory
{
    /// <summary>
    /// The provider name a configuration file selects this factory by (<c>Ai:Provider</c>), compared
    /// case-insensitively. Stable and vendor-shaped, e.g. <c>Anthropic</c>.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Builds the provider client for the given, already validated, settings.
    /// </summary>
    /// <remarks>
    /// One validation rule serves every adapter: <see cref="AiSettings"/> itself (its data annotations
    /// and <see cref="AiSettings.Validate"/>, run on start by <c>AddMmcaChatClient</c>) has already
    /// refused an enabled section with a blank <see cref="AiSettings.Provider"/>,
    /// <see cref="AiSettings.Model"/> or <see cref="AiSettings.ApiKey"/>, an invalid endpoint or timeout.
    /// An implementation therefore reads those values as present and repeats none of the checks, so
    /// every adapter fails the same way, at startup, with the same message. A caller that invokes
    /// this method directly passes settings that satisfy the same rule.
    /// </remarks>
    /// <param name="settings">The bound and validated <c>Ai</c> section, with <see cref="AiSettings.Enabled"/> true.</param>
    /// <param name="serviceProvider">The host's service provider, for adapters that need a logger or an <c>HttpClient</c> factory.</param>
    /// <returns>An ungoverned client, which the caller wraps. Ownership passes to the pipeline.</returns>
    IChatClient Create(AiSettings settings, IServiceProvider serviceProvider);
}
