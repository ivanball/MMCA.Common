using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.API.Controllers.Notifications;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;

namespace MMCA.Common.API.Notifications;

/// <summary>
/// Keeps each of the framework's notification controllers only in a host that registered the services
/// its constructor takes. Any other host has no such routes: they answer 404 and are absent from its
/// OpenAPI document.
/// </summary>
/// <remarks>
/// MVC discovers the controllers when the built host first reads its endpoints, so the collection is
/// read complete and the order of the registrations does not matter. One missing service leaves the
/// whole controller out, because none of its actions could be served.
/// <see cref="ICurrentUserService"/> does not decide: every host registers it, and a host that forgot
/// to must fail loudly instead of losing its routes.
/// </remarks>
/// <param name="services">The host's service collection.</param>
internal sealed class NotificationControllerFeatureProvider(IServiceCollection services)
    : IApplicationFeatureProvider<ControllerFeature>
{
    private static readonly Type[] NotificationControllers =
        [typeof(InboxController), typeof(NotificationsController), typeof(DevicesController)];

    /// <inheritdoc />
    public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
    {
        foreach (var controller in feature.Controllers.Where(c => NotificationControllers.Contains(c.AsType())).ToList())
        {
            var deciding = controller.GetConstructors()
                .Single()
                .GetParameters()
                .Select(parameter => parameter.ParameterType)
                .Where(service => service != typeof(ICurrentUserService));

            if (!deciding.All(IsRegistered))
            {
                feature.Controllers.Remove(controller);
            }
        }
    }

    /// <summary>Whether the host registered the service, by its own type or as an open generic.</summary>
    private bool IsRegistered(Type service) =>
        services.Any(descriptor => !descriptor.IsKeyedService
            && (descriptor.ServiceType == service
                || service.IsConstructedGenericType && descriptor.ServiceType == service.GetGenericTypeDefinition()));
}
