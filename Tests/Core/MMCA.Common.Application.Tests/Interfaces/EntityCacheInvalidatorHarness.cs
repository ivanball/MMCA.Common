using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.UseCases.Decorators;
using MMCA.Common.Application.UseCases.Markers;
using MMCA.Common.Shared.Abstractions;
using Moq;

namespace MMCA.Common.Application.Tests.Interfaces;

/// <summary>An aggregate whose cached reads the tests evict.</summary>
public sealed class InvalidatorCustomer;

/// <summary>A second aggregate, whose cached reads must survive an eviction of the first.</summary>
public sealed class InvalidatorOrder;

/// <summary>A cacheable read of one customer, keyed under the customer's entity prefix.</summary>
public sealed record GetInvalidatorCustomerQuery(int Id) : IQueryCacheable
{
    public string CacheKey => EntityCachePrefix.For<InvalidatorCustomer>() + Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public TimeSpan CacheDuration => TimeSpan.FromMinutes(5);
}

/// <summary>A cacheable read of one order, keyed under the order's entity prefix.</summary>
public sealed record GetInvalidatorOrderQuery(int Id) : IQueryCacheable
{
    public string CacheKey => EntityCachePrefix.For<InvalidatorOrder>() + Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public TimeSpan CacheDuration => TimeSpan.FromMinutes(5);
}

/// <summary>A command that evicts the customer's entity prefix through the command pipeline.</summary>
public sealed record ChangeInvalidatorCustomerCommand : ICacheInvalidating<InvalidatorCustomer>;

/// <summary>
/// Composes the eviction scenarios of item 14 from the framework's own registration call
/// (<c>AddApplication()</c>, optionally <c>AddQueryCaching()</c>) plus the two pieces a host's
/// infrastructure supplies: a scoped <see cref="ITenantContext"/> and a singleton
/// <see cref="ICacheService"/>. The REAL caching decorators are built through
/// <see cref="ActivatorUtilities"/> inside each scope, so they see the scope's tenant exactly as
/// the pipeline would.
/// </summary>
internal sealed class EntityCacheInvalidatorHarness : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    internal EntityCacheInvalidatorHarness(bool withQueryCaching = true, bool registerCache = true)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(Logs));
        services.AddScoped<ITenantContext, SettableTenantContext>();
        if (registerCache)
        {
            services.AddSingleton<ICacheService>(Cache);
        }

        if (withQueryCaching)
        {
            services.AddQueryCaching();
        }

        services.AddApplication();
        Services = services;
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    internal PrefixHonouringCache Cache { get; } = new();

    internal CapturingLoggerProvider Logs { get; } = new();

    internal IServiceCollection Services { get; }

    /// <summary>Opens a scope resolved to <paramref name="tenantId"/>, or unresolved for null.</summary>
    internal AsyncServiceScope Scope(string? tenantId)
    {
        var scope = _provider.CreateAsyncScope();
        if (tenantId is not null)
        {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(tenantId);
        }

        return scope;
    }

    /// <summary>Resolves the invalidator in a scope of <paramref name="tenantId"/> and evicts <typeparamref name="TEntity"/>.</summary>
    /// <typeparam name="TEntity">The entity whose cached reads are evicted.</typeparam>
    internal async Task InvalidateAsync<TEntity>(string? tenantId, CancellationToken cancellationToken = default)
    {
        await using var scope = Scope(tenantId);
        await scope.ServiceProvider.GetRequiredService<IEntityCacheInvalidator>()
            .InvalidateAsync<TEntity>(cancellationToken);
    }

    /// <summary>
    /// Reads <paramref name="query"/> through the real <see cref="CachingQueryDecorator{TQuery,TResult}"/>
    /// in a scope of <paramref name="tenantId"/>; on a miss the handler answers <paramref name="handlerAnswer"/>.
    /// </summary>
    /// <typeparam name="TQuery">The cacheable query type.</typeparam>
    internal async Task<string> ReadAsync<TQuery>(string? tenantId, TQuery query, string handlerAnswer)
        where TQuery : IQueryCacheable
    {
        await using var scope = Scope(tenantId);
        var inner = new Mock<IQueryHandler<TQuery, Result<string>>>();
        inner.Setup(h => h.HandleAsync(It.IsAny<TQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(handlerAnswer));

        var decorator = ActivatorUtilities.CreateInstance<CachingQueryDecorator<TQuery, Result<string>>>(
            scope.ServiceProvider, inner.Object);
        var result = await decorator.HandleAsync(query);
        return result.Value!;
    }

    /// <summary>Runs <paramref name="command"/> through the real <see cref="CachingCommandDecorator{TCommand,TResult}"/> in a scope of <paramref name="tenantId"/>.</summary>
    /// <typeparam name="TCommand">The command type.</typeparam>
    internal async Task RunCommandAsync<TCommand>(string? tenantId, TCommand command)
    {
        await using var scope = Scope(tenantId);
        var inner = new Mock<ICommandHandler<TCommand, Result>>();
        inner.Setup(h => h.HandleAsync(It.IsAny<TCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());

        var decorator = ActivatorUtilities.CreateInstance<CachingCommandDecorator<TCommand, Result>>(
            scope.ServiceProvider, inner.Object);
        await decorator.HandleAsync(command);
    }

    public ValueTask DisposeAsync() => _provider.DisposeAsync();

    /// <summary>
    /// An in-memory <see cref="ICacheService"/> that honours prefix removal the way the shipped stores
    /// do (a non-empty prefix must end at a <c>:</c> boundary) and records every prefix it was asked
    /// to remove. <see cref="FailWith"/> makes every call throw.
    /// </summary>
    internal sealed class PrefixHonouringCache : ICacheService
    {
        private readonly ConcurrentDictionary<string, object?> _entries = new(StringComparer.Ordinal);

        internal ConcurrentQueue<string> RemovedPrefixes { get; } = new();

        internal Exception? FailWith { get; set; }

        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
        {
            Guard(cancellationToken);
            return Task.FromResult(_entries.TryGetValue(key, out var value) ? (T?)value : default);
        }

        public Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken cancellationToken = default)
        {
            Guard(cancellationToken);
            return Task.FromResult(_entries.TryGetValue(key, out var value) ? (true, (T?)value) : (false, default));
        }

        public Task<T?> GetFromSharedStoreAsync<T>(string key, CancellationToken cancellationToken = default) =>
            GetAsync<T>(key, cancellationToken);

        public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null, CancellationToken cancellationToken = default)
        {
            Guard(cancellationToken);
            _entries[key] = value;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            Guard(cancellationToken);
            _entries.TryRemove(key, out _);
            return Task.CompletedTask;
        }

        public Task RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        {
            Guard(cancellationToken);
            if (prefix.Length > 0 && prefix[^1] != ':')
            {
                throw new ArgumentException("A prefix must end at a ':' boundary.", nameof(prefix));
            }

            RemovedPrefixes.Enqueue(prefix);
            foreach (var key in _entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
            {
                _entries.TryRemove(key, out _);
            }

            return Task.CompletedTask;
        }

        public async Task<T> GetOrCreateAsync<T>(
            string key,
            Func<CancellationToken, Task<T>> factory,
            TimeSpan? expiration = null,
            CancellationToken cancellationToken = default)
        {
            Guard(cancellationToken);
            if (_entries.TryGetValue(key, out var existing))
            {
                return (T)existing!;
            }

            var created = await factory(cancellationToken);
            _entries[key] = created;
            return created;
        }

        private void Guard(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailWith is not null)
            {
                throw FailWith;
            }
        }
    }

    /// <summary>A scoped tenant context the test sets once per scope, as the edge middleware does.</summary>
    internal sealed class SettableTenantContext : ITenantContext
    {
        public string? TenantId { get; private set; }

        public bool IsResolved => TenantId is not null;

        public bool IsAllTenants => false;

        public void SetTenant(string tenantId) => TenantId = tenantId;

        public void SetAllTenants() =>
            throw new NotSupportedException("No test of item 14 declares an all-tenants scope.");
    }

    /// <summary>Captures every log entry at or above Information, whoever writes it.</summary>
    internal sealed class CapturingLoggerProvider : ILoggerProvider
    {
        internal ConcurrentQueue<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    owner.Entries.Enqueue((logLevel, exception, formatter(state, exception)));
                }
            }
        }
    }
}
