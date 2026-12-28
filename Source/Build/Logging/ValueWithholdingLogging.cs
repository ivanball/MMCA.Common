using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MMCA.Common.Logging;

/// <summary>Puts <see cref="ValueWithholdingLoggerFactory"/> in front of the host's logger factory.</summary>
/// <remarks>
/// One source file in two assemblies: <c>AddInfrastructure</c> calls it, because a host with a database is one
/// whose errors can quote a value, and <c>AddServiceDefaults</c> calls it again after it turned redaction on,
/// because that adds a logger factory of its own and the last one registered is the one resolved.
/// </remarks>
internal static class ValueWithholdingLogging
{
    /// <summary>
    /// Wraps the last registered <see cref="ILoggerFactory"/>. Nothing happens when there is none, or when the
    /// last one is the wrapper already, whichever assembly put it there.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <returns>The same services.</returns>
    internal static IServiceCollection AddValueWithholding(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var last = services.LastOrDefault(static service => service.ServiceType == typeof(ILoggerFactory) && !service.IsKeyedService);
        if (last is null || IsWrapper(last))
        {
            return services;
        }

        // Appended, with the original left in place: a second EnableRedaction or EnableEnrichment call adds its
        // factory only when it finds none, so taking the original away would let it land behind the wrapper.
        var original = new OriginalFactory();
        services.Add(original.Describe(last));
        services.AddSingleton<ILoggerFactory>(original.Wrap);
        return services;
    }

    // By name: the type of the other assembly's copy of this file is another type.
    private static bool IsWrapper(ServiceDescriptor service) =>
        string.Equals(service.ImplementationFactory?.Target?.GetType().FullName, typeof(OriginalFactory).FullName, StringComparison.Ordinal);

    /// <summary>The logger factory that was there, registered once more under a key only its wrapper knows.</summary>
    private sealed class OriginalFactory
    {
        public ServiceDescriptor Describe(ServiceDescriptor service)
        {
            if (service.ImplementationType is { } type)
            {
                return new(typeof(ILoggerFactory), this, type, service.Lifetime);
            }

            return service.ImplementationInstance is { } instance
                ? new(typeof(ILoggerFactory), this, instance)
                : new(typeof(ILoggerFactory), this, (provider, _) => service.ImplementationFactory!(provider), service.Lifetime);
        }

        public ValueWithholdingLoggerFactory Wrap(IServiceProvider provider) =>
            new(provider.GetRequiredKeyedService<ILoggerFactory>(this));
    }
}
