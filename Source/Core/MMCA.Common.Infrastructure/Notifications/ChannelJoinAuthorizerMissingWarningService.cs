using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;

namespace MMCA.Common.Infrastructure.Notifications;

/// <summary>
/// Emits one startup Warning when push notifications are registered and no
/// <see cref="IChannelJoinAuthorizer"/> is, because <see cref="NotificationHub"/> then refuses every
/// channel join (fail closed). The warning makes that visible once, at startup, rather than only on
/// the first refused join.
/// </summary>
/// <param name="serviceProviderIsService">Answers whether an authorizer is registered, without resolving one.</param>
/// <param name="logger">Logger for the startup warning.</param>
internal sealed partial class ChannelJoinAuthorizerMissingWarningService(
    IServiceProviderIsService serviceProviderIsService,
    ILogger<ChannelJoinAuthorizerMissingWarningService> logger) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Checked at start, not at registration: a host may register its authorizer after
        // AddPushNotifications.
        if (!serviceProviderIsService.IsService(typeof(IChannelJoinAuthorizer)))
        {
            LogNoChannelJoinAuthorizer(logger, nameof(IChannelJoinAuthorizer));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Push notifications are registered without an {InterfaceName}: the notification hub refuses every channel join. Register one if the host uses live channels.")]
    private static partial void LogNoChannelJoinAuthorizer(ILogger logger, string interfaceName);
}
