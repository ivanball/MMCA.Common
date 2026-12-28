using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Services.Resilience;
using MMCA.Common.Infrastructure.Tests.Context.HandlerScopes;
using MMCA.Common.Infrastructure.Tests.TestDoubles;

namespace MMCA.Common.Infrastructure.Tests.Concurrency;

/// <summary>The host and the failed saves the conflict retry tests share.</summary>
internal static class ConflictRetryDoubles
{
    /// <summary>
    /// The composed host of the handler scope tests, with one scoped service that records when its
    /// scope is disposed.
    /// </summary>
    /// <returns>The host.</returns>
    public static Task<HandlerScopeHost> StartHostAsync() =>
        HandlerScopeHost.StartAsync(configure: static (services, _) =>
        {
            services.AddSingleton<RetryTrace>();
            services.AddScoped<ScopeProbe>();
        });

    /// <summary>The retry as an app gets it: from the root container, as a singleton handler would.</summary>
    /// <param name="host">The host.</param>
    /// <returns>The registered retry.</returns>
    public static IConflictRetry RetryOf(HandlerScopeHost host) => host.Services.GetRequiredService<IConflictRetry>();

    /// <summary>A save that lost to another writer.</summary>
    /// <returns>The exception.</returns>
    public static Exception ConcurrencyConflict() =>
        new DbUpdateConcurrencyException("The database operation was expected to affect 1 row(s), but actually affected 0 row(s).");

    /// <summary>A save a unique index refused.</summary>
    /// <returns>The exception.</returns>
    public static Exception UniqueViolation() =>
        new DbUpdateException(
            "An error occurred while saving the entity changes.",
            SqlExceptionFactory.Create(2601, "Cannot insert duplicate key row in object 'dbo.Orders' with unique index 'IX_Orders_Number'."));
}

/// <summary>What happened, in order.</summary>
internal sealed class RetryTrace
{
    private readonly ConcurrentQueue<string> _entries = new();
    private int _scopes;

    /// <summary>Gets the entries in the order they were added.</summary>
    public IReadOnlyList<string> Entries => [.. _entries];

    /// <summary>Adds an entry.</summary>
    /// <param name="entry">The entry.</param>
    public void Add(string entry) => _entries.Enqueue(entry);

    /// <summary>The number of the next scope that resolves a probe.</summary>
    /// <returns>The number, from 1.</returns>
    public int NextScope() => Interlocked.Increment(ref _scopes);
}

/// <summary>
/// A scoped service that can only be disposed asynchronously, and takes a while to do it: a scope
/// disposed synchronously throws, and one whose disposal is not awaited records its entry too late.
/// </summary>
internal sealed class ScopeProbe(RetryTrace trace) : IAsyncDisposable
{
    /// <summary>Gets the number of the scope, in the order the probes were resolved.</summary>
    public int Number { get; } = trace.NextScope();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await Task.Delay(TimeSpan.FromMilliseconds(20));
        trace.Add(string.Create(CultureInfo.InvariantCulture, $"scope {Number} disposed"));
    }
}
