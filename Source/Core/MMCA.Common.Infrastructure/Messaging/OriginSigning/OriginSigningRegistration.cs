using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Infrastructure.Persistence.Interceptors;

namespace MMCA.Common.Infrastructure.Messaging.OriginSigning;

/// <summary>
/// Registers origin signing (STRIDE-S-001/T-001) once, whichever of <c>AddInfrastructure</c> and
/// <c>AddBrokerMessaging</c> runs first: the bound and validated settings, the signer and the row
/// signing interceptor. Every call is idempotent.
/// </summary>
internal static class OriginSigningRegistration
{
    /// <summary>Registers the settings, the signer and the row signing interceptor.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration holding <see cref="OriginSigningSettings.SectionName"/>.</param>
    internal static void AddOriginSigning(this IServiceCollection services, IConfiguration configuration)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(OriginSigner)))
        {
            return;
        }

        services.AddOptions<OriginSigningSettings>()
            .Bind(configuration.GetSection(OriginSigningSettings.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<OriginSigningSettings>, OriginSigningSettingsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<OriginSigner>();
        services.TryAddSingleton<OriginSigningSaveChangesInterceptor>();
    }

    /// <summary>
    /// Adds the startup Warning for a host that restores origins from a broker or internal-command rows
    /// with signing inactive (see <see cref="OriginSigningNoticeService"/>). Idempotent.
    /// </summary>
    /// <param name="services">The service collection.</param>
    internal static void AddOriginSigningNotice(this IServiceCollection services) =>
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OriginSigningNoticeService>());
}
