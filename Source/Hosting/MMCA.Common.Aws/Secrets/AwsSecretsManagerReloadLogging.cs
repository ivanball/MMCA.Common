using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MMCA.Common.Aws.Secrets;

/// <summary>
/// Attaches the host's logger to the Secrets Manager configuration provider when the host starts, so a
/// failed timed reload is logged instead of only recorded. The provider is built while the
/// configuration loads, before the service provider (and its logging) exists, which is why the logger
/// arrives here rather than through its constructor. Registered only when a reload interval is set,
/// since a provider that reads once never reloads.
/// </summary>
/// <param name="source">The source <c>AddAwsSecretsManagerConfiguration</c> added.</param>
/// <param name="loggerFactory">Creates the logger a failed reload is written to, in the provider's category.</param>
internal sealed class AwsSecretsManagerReloadLogging(
    AwsSecretsManagerConfigurationSource source,
    ILoggerFactory loggerFactory) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (source.Provider is { } provider)
        {
            provider.ReloadLogger = loggerFactory.CreateLogger<AwsSecretsManagerConfigurationProvider>();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
