using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;

namespace MMCA.Common.Application.Notifications;

/// <summary>
/// Fails startup when <c>AddNotificationApplicationServices()</c> was called but nothing registered an
/// <see cref="INotificationRecipientProvider"/>: every send would otherwise fail with no recipients.
/// Checked at start, not at registration, so the host may register its provider before or after the
/// notification services.
/// </summary>
/// <param name="serviceProviderIsService">Answers whether a provider is registered, without resolving one.</param>
internal sealed class NotificationRecipientProviderValidator(IServiceProviderIsService serviceProviderIsService)
    : IValidateOptions<NotificationSettings>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, NotificationSettings options) =>
        serviceProviderIsService.IsService(typeof(INotificationRecipientProvider))
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                "Notifications are registered (AddNotificationApplicationServices()) but no INotificationRecipientProvider is. "
                + "Register the host's provider, for example services.AddScoped<INotificationRecipientProvider, MyRecipientProvider>().");
}
