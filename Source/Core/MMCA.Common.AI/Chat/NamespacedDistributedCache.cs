using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace MMCA.Common.AI.Chat;

/// <summary>
/// Prefixes every key the response cache writes with this application's namespace, so two
/// applications on one Redis server never read or overwrite each other's cached responses.
/// </summary>
/// <remarks>
/// <para>
/// The response cache keys on a hash of the request, so two applications sending the same prompt
/// would otherwise resolve to one entry. The framework's other Redis writers qualify their keys with
/// the application namespace inside the framework; this package references no MMCA project
/// (ADR-120), so it reads the same configuration key itself rather than calling that code.
/// </para>
/// <para>
/// The prefix lives here and not in <c>RedisCacheOptions.InstanceName</c>: that option prefixes
/// every <see cref="IDistributedCache"/> key of the host, including the cross-service keys one
/// service writes for another, which would then stop resolving.
/// </para>
/// </remarks>
/// <param name="inner">The registered distributed cache.</param>
/// <param name="prefix">The prefix prepended to every key; ends in <c>:</c>.</param>
/// <param name="timeToLive">The lifetime given to an entry written without an expiry of its own (<see cref="AiSettings.CacheTtl"/>).</param>
internal sealed class NamespacedDistributedCache(IDistributedCache inner, string prefix, TimeSpan timeToLive) : IDistributedCache
{
    /// <summary>The configuration key that names the application namespace.</summary>
    internal const string NamespaceConfigurationKey = "Application:Namespace";

    /// <summary>Used when neither configuration nor the host environment names the application.</summary>
    internal const string FallbackNamespace = "app";

    /// <summary>Gets the prefix prepended to every key.</summary>
    internal string Prefix { get; } = prefix;

    /// <summary>
    /// Builds the prefix: <c>Application:Namespace</c> when set, otherwise the host's application
    /// name, otherwise <see cref="FallbackNamespace"/>, followed by <c>:ai:</c>.
    /// </summary>
    /// <param name="configuration">Application configuration, or <see langword="null"/>.</param>
    /// <param name="environment">The host environment, or <see langword="null"/>.</param>
    /// <returns>The key prefix for this application's cached responses.</returns>
    internal static string ResolvePrefix(IConfiguration? configuration, IHostEnvironment? environment)
    {
        var name = configuration?[NamespaceConfigurationKey];
        if (string.IsNullOrWhiteSpace(name))
        {
            name = environment?.ApplicationName;
        }

        return string.Concat(string.IsNullOrWhiteSpace(name) ? FallbackNamespace : name.Trim(), ":ai:");
    }

    /// <inheritdoc />
    public byte[]? Get(string key) => inner.Get(Qualify(key));

    /// <inheritdoc />
    public Task<byte[]?> GetAsync(string key, CancellationToken token = default) =>
        inner.GetAsync(Qualify(key), token);

    /// <inheritdoc />
    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) =>
        inner.Set(Qualify(key), value, WithLifetime(options));

    /// <inheritdoc />
    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) =>
        inner.SetAsync(Qualify(key), value, WithLifetime(options), token);

    /// <inheritdoc />
    public void Refresh(string key) => inner.Refresh(Qualify(key));

    /// <inheritdoc />
    public Task RefreshAsync(string key, CancellationToken token = default) =>
        inner.RefreshAsync(Qualify(key), token);

    /// <inheritdoc />
    public void Remove(string key) => inner.Remove(Qualify(key));

    /// <inheritdoc />
    public Task RemoveAsync(string key, CancellationToken token = default) =>
        inner.RemoveAsync(Qualify(key), token);

    private string Qualify(string key) => string.Concat(Prefix, key);

    /// <summary>
    /// The caller's options when they carry any expiry, otherwise options expiring after the configured
    /// lifetime. The response cache writes with no expiry, which on Redis means an entry that lives
    /// until the server evicts it; an expiry a caller did set is its decision and is kept.
    /// </summary>
    private DistributedCacheEntryOptions WithLifetime(DistributedCacheEntryOptions? options) =>
        options is { AbsoluteExpiration: not null } or { AbsoluteExpirationRelativeToNow: not null } or { SlidingExpiration: not null }
            ? options
            : new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = timeToLive };
}
