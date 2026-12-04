using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MMCA.Common.Infrastructure.Messaging.Transports.RabbitMq;

/// <summary>
/// Emits one startup Warning when the RabbitMQ transport is configured with the broker's default
/// <c>guest</c>/<c>guest</c> credentials (including no connection string at all, which falls back to
/// them) or with a cleartext <c>amqp://</c> URI, in a host that is not Development (or has no
/// registered environment, which reads as production). It warns and does not refuse: the
/// connection is still made as configured.
/// </summary>
/// <param name="findings">What is wrong with the configured connection, already phrased for the log line.</param>
/// <param name="environment">The host environment, if one is registered.</param>
/// <param name="logger">Logger for the startup notice.</param>
internal sealed partial class RabbitMqConnectionSecurityNoticeService(
    string findings,
    IHostEnvironment? environment,
    ILogger<RabbitMqConnectionSecurityNoticeService> logger) : IHostedService
{
    /// <summary>The setting the notice names: the broker URI the transport connects with.</summary>
    internal const string ConnectionStringSetting = "MessageBus:ConnectionString";

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (environment?.IsDevelopment() != true)
        {
            LogInsecureConnection(logger, ConnectionStringSetting, findings, environment?.EnvironmentName ?? "(none registered)");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// What, if anything, is weak about the broker connection <paramref name="uri"/> describes:
    /// the default <c>guest</c>/<c>guest</c> credentials (no URI, no user info, or user <c>guest</c>
    /// with no password or password <c>guest</c>) and a cleartext <c>amqp://</c> scheme (no URI
    /// connects to <c>amqp://localhost:5672</c>).
    /// </summary>
    /// <param name="uri">The parsed connection URI, or <see langword="null"/> when none is configured.</param>
    /// <returns>The findings joined into one phrase, or <see langword="null"/> when there are none.</returns>
    internal static string? Describe(Uri? uri)
    {
        var defaultCredentials = uri is null || UsesDefaultCredentials(uri.UserInfo);
        var cleartext = uri is null || string.Equals(uri.Scheme, "amqp", StringComparison.OrdinalIgnoreCase);

        return (defaultCredentials, cleartext) switch
        {
            (true, true) => "uses the default guest/guest credentials over cleartext amqp://",
            (true, false) => "uses the default guest/guest credentials",
            (false, true) => "uses cleartext amqp://",
            _ => null,
        };
    }

    private static bool UsesDefaultCredentials(string userInfo)
    {
        if (string.IsNullOrEmpty(userInfo))
        {
            return true;
        }

        var separator = userInfo.IndexOf(':', StringComparison.Ordinal);
        var user = Uri.UnescapeDataString(separator >= 0 ? userInfo[..separator] : userInfo);
        var password = separator >= 0 ? Uri.UnescapeDataString(userInfo[(separator + 1)..]) : string.Empty;

        return string.Equals(user, "guest", StringComparison.Ordinal)
            && (password.Length == 0 || string.Equals(password, "guest", StringComparison.Ordinal));
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "MessageBus:Provider is RabbitMq and {Setting} {Findings}, but this host's environment is {EnvironmentName}, not Development. Set it to an amqps:// URI with credentials of its own.")]
    private static partial void LogInsecureConnection(ILogger logger, string setting, string findings, string environmentName);
}
