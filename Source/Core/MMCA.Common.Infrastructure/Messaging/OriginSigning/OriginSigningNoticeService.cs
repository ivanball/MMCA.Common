using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MMCA.Common.Infrastructure.Messaging.OriginSigning;

/// <summary>
/// One startup Warning, outside Development, when a host restores origins from a broker or from
/// internal-command rows without origin signing (no key, or <c>Mode</c> Off): anyone able to publish to
/// the broker or write those rows can then run handlers as any user and tenant (STRIDE-S-001/T-001).
/// Registered by <c>AddBrokerMessaging</c> and by the internal-command processor; an in-process host
/// with neither gets none.
/// </summary>
internal sealed partial class OriginSigningNoticeService(
    OriginSigner signer,
    IOptions<OriginSigningSettings> settings,
    ILogger<OriginSigningNoticeService> logger,
    IHostEnvironment? environment = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (signer.IsActive || environment?.IsDevelopment() == true)
        {
            return Task.CompletedTask;
        }

        LogUnsigned(logger, settings.Value.Mode, environment?.EnvironmentName ?? "(none registered)");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Origin signing is inactive (MessageBus:OriginSigning Mode {Mode}, or no key configured) on a host that restores the user, roles, permissions and tenant of broker messages or internal-command rows, and this host's environment is {EnvironmentName}, not Development. Anyone able to publish to the broker or write those rows can run handlers as any user and tenant. Configure MessageBus:OriginSigning:Keys and CurrentKeyId from a secret store in every service, with Mode Enforce and an EnforceAfterUtc after the deployment.")]
    private static partial void LogUnsigned(ILogger logger, OriginSigningMode mode, string environmentName);
}
