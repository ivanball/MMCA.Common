using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Redis;
using StackExchange.Redis;

namespace MMCA.Common.Aspire.Caching;

/// <summary>
/// Builds the StackExchange.Redis <see cref="ConfigurationOptions"/> for a framework Redis connection
/// this package opens outside Aspire's Redis client (the PING health check's own connection, when no
/// client is registered), running the same post-configure steps Aspire's client options go through.
/// <para>
/// This is how that connection reaches a Redis configurator (MMCA.Common.Infrastructure's
/// <c>IRedisConfigurationOptionsConfigurator</c>, for example the Entra token configurator of
/// MMCA.Common.Azure) without this package referencing Infrastructure: the configurator registration
/// adds an <see cref="IPostConfigureOptions{TOptions}"/> of <see cref="ConfigurationOptions"/>, and
/// both sides name only that StackExchange.Redis type and the options abstractions.
/// </para>
/// </summary>
internal static class RedisConfigurationOptionsPipeline
{
    /// <summary>
    /// The options for <paramref name="connectionString"/> with the framework's timeouts
    /// (<see cref="RedisTimeoutDefaults"/>) and then every registered post-configure step applied.
    /// </summary>
    /// <param name="services">The provider holding the post-configure steps.</param>
    /// <param name="connectionString">The Redis connection string.</param>
    /// <returns>The configured options.</returns>
    internal static ConfigurationOptions CreateConfigured(IServiceProvider services, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = ConfigurationOptions.Parse(connectionString);
        RedisTimeoutDefaults.Apply(options, connectionString);
        foreach (var postConfigure in services.GetServices<IPostConfigureOptions<ConfigurationOptions>>())
        {
            postConfigure.PostConfigure(Options.DefaultName, options);
        }

        return options;
    }
}
