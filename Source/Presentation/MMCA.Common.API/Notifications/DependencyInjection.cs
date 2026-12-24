using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.Controllers.Notifications;

namespace MMCA.Common.API.Notifications;

/// <summary>
/// Notification module API-layer DI extensions.
/// </summary>
public static class DependencyInjection
{
    extension(IMvcBuilder builder)
    {
        /// <summary>
        /// Adds the Common notification API controllers to the MVC application parts. This makes the
        /// dependency explicit rather than enabling something otherwise absent: a host that references
        /// MMCA.Common.API usually discovers these controllers already, because the SDK-generated
        /// <c>MvcApplicationPartsAssemblyInfo</c> lists every referenced assembly that depends on MVC,
        /// so this call is not what decides. Adding the part again is a no-op. In a host composed with
        /// <c>AddAPI</c> each controller is routed and documented only when the built host holds the
        /// services it takes: call <c>AddNotificationApplicationServices</c>, before or after this, for the
        /// inbox and the sender's side. Without them those routes answer 404. The device registrations
        /// need an <c>IPushDeviceRegistrar</c>, which <c>AddInfrastructure</c> registers.
        /// </summary>
        /// <returns>The MVC builder for chaining.</returns>
        public IMvcBuilder AddNotificationControllers()
        {
            builder.AddApplicationPart(typeof(NotificationsController).Assembly);
            return builder;
        }
    }
}
