using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MMCA.Common.UI.Web.ClientConfig;

/// <summary>
/// Collects the app-specific sections a host adds to the <c>/client-config</c> document on top of
/// the framework's <c>Api</c> and <c>Modules</c> sections (see <see cref="ClientConfigEndpointExtensions"/>). Built
/// once per request, so a section can read request-scoped services and current configuration. A
/// section added under one of the forwarded Common.UI names (<c>Layout</c>, <c>Registration</c>,
/// <c>SignIn</c>, <c>Legal</c>) replaces the forwarded copy.
/// </summary>
/// <remarks>
/// Everything added here is served ANONYMOUSLY to every browser before sign-in. Add only values the
/// public site would render anyway (public contact details, public feature URLs),
/// never a secret.
/// </remarks>
public sealed class ClientConfigBuilder
{
    private readonly Dictionary<string, object?> _sections = [with(StringComparer.OrdinalIgnoreCase)];

    internal ClientConfigBuilder(HttpContext httpContext) => HttpContext = httpContext;

    /// <summary>Gets the request being answered.</summary>
    public HttpContext HttpContext { get; }

    /// <summary>Gets the request's service provider.</summary>
    public IServiceProvider Services => HttpContext.RequestServices;

    /// <summary>Gets the host configuration.</summary>
    public IConfiguration Configuration => Services.GetRequiredService<IConfiguration>();

    internal IReadOnlyDictionary<string, object?> Sections => _sections;

    /// <summary>
    /// Adds one top-level section to the document. The value is serialized with the web JSON
    /// defaults (camelCase members), and the WASM client reads it back through configuration binding,
    /// which is case-insensitive.
    /// </summary>
    /// <param name="name">The section name, for example <c>Support</c>. <c>Api</c> and <c>Modules</c> are reserved; <c>OAuth</c> is written by the framework from <c>IOAuthUISettings</c>, so a host does not add it.</param>
    /// <param name="value">The section's value, typically an anonymous object.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is blank, is a reserved framework section (<c>Api</c>, <c>Modules</c>), or was already added.
    /// </exception>
    public ClientConfigBuilder Add(string name, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (string.Equals(name, ClientConfigEndpointExtensions.ApiSectionName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, ClientConfigEndpointExtensions.ModulesSectionName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"The '{name}' section is written by the framework and cannot be replaced.",
                nameof(name));
        }

        if (!_sections.TryAdd(name, value))
        {
            throw new ArgumentException($"The client-config section '{name}' was already added.", nameof(name));
        }

        return this;
    }
}
