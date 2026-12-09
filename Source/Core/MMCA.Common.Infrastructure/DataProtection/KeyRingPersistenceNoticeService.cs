using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MMCA.Common.Infrastructure.DataProtection;

/// <summary>
/// Emits one startup Warning when a framework feature that stores data under the DataProtection key
/// ring (two-factor secrets, webhook signing secrets, session cookies) runs outside Development with
/// no key-ring persistence configured.
/// <para>
/// Without persistence the ring is the process default: kept on the local file system, or in memory
/// where that is not writable. A container restart, a redeploy or a second replica then works under a
/// different ring, and everything protected under the old one becomes unreadable: enrolled users
/// cannot complete a two-factor sign-in, webhook deliveries cannot be signed, and a session cookie
/// written by one replica reads as absent on another. The persistence calls are the vendor adapters'
/// (<c>AddAzureDataProtection</c>, <c>AddAwsDataProtection</c>, <c>AddGoogleCloudDataProtection</c>)
/// or the host's own <c>PersistKeysTo...</c>; each sets <see cref="KeyManagementOptions.XmlRepository"/>,
/// which is what this checks.
/// </para>
/// <para>
/// It warns and does not refuse, because only the host knows whether it runs one long-lived instance on
/// a persistent disk. Azure App Service is skipped: the platform shares a persisted ring across a
/// site's instances without any configuration.
/// </para>
/// </summary>
/// <param name="features">The features that registered a dependency on the key ring.</param>
/// <param name="keyManagement">The resolved key-management options.</param>
/// <param name="logger">Logger for the startup notice.</param>
/// <param name="environment">The host environment, if one is registered; none reads as production.</param>
internal sealed partial class KeyRingPersistenceNoticeService(
    IEnumerable<KeyRingDependentFeature> features,
    IOptions<KeyManagementOptions> keyManagement,
    ILogger<KeyRingPersistenceNoticeService> logger,
    IHostEnvironment? environment = null) : IHostedService
{
    /// <summary>
    /// The variable Azure App Service sets on every instance; the platform persists the ring itself
    /// wherever it is present.
    /// </summary>
    internal const string AppServiceInstanceVariable = "WEBSITE_INSTANCE_ID";

    /// <summary>Reads an environment variable; replaced in tests.</summary>
    internal Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (environment?.IsDevelopment() == true
            || keyManagement.Value.XmlRepository is not null
            || !string.IsNullOrEmpty(GetEnvironmentVariable(AppServiceInstanceVariable)))
        {
            return Task.CompletedTask;
        }

        var protectedData = string.Join(
            ", ",
            features.Select(feature => feature.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

        LogUnpersistedKeyRing(logger, protectedData, environment?.EnvironmentName ?? "(none registered)");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The DataProtection key ring protecting {ProtectedData} is not persisted, and this host's environment is {EnvironmentName}, not Development. A restart, a redeploy or a second replica will use a different key ring and leave that data unreadable. Persist the key ring with AddAzureDataProtection, AddAwsDataProtection, AddGoogleCloudDataProtection or PersistKeysTo... .")]
    private static partial void LogUnpersistedKeyRing(ILogger logger, string protectedData, string environmentName);
}
