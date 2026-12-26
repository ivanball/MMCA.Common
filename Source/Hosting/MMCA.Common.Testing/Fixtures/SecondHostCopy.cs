using System.Globalization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Administration;
using MMCA.Common.Infrastructure.Persistence.InternalCommands.Processing;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Testing.Support;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Testing.Fixtures;

/// <summary>
/// A second copy of a host over the same databases, which stops only when its background work is done:
/// <c>await using var other = new SecondHostCopy&lt;Program&gt;(fixture.AnotherFactory());</c>.
/// <para>
/// What a copy has claimed in the outbox or in the internal-command queue stays claimed for the whole
/// lease (five minutes by default). A copy stopped in the middle of that work leaves the first copy, and
/// the next test, waiting for the lease. Disposing this one waits until no row is claimed, and none is
/// due that the copy could claim in the next moment, and then disposes the host.
/// </para>
/// </summary>
/// <remarks>
/// A claim does not say which copy holds it, so work the first copy has claimed is waited for too, and
/// so is a failed row waiting for its next attempt, which keeps its claim until then. Only the queues
/// this copy drains are looked at. Rows that are due but that nobody claims within the timeout do not
/// fail the test: they are free for the copy that is still there.
/// </remarks>
/// <typeparam name="TEntryPoint">The host's entry-point class, typically its <c>Program</c>.</typeparam>
/// <param name="factory">The copy. It is disposed with this object.</param>
/// <param name="timeout">How long disposing waits for the work. Defaults to 60 seconds.</param>
public sealed class SecondHostCopy<TEntryPoint>(WebApplicationFactory<TEntryPoint> factory, TimeSpan? timeout = null) : IAsyncDisposable
    where TEntryPoint : class
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(60);
    private bool _disposed;

    /// <summary>The copy: its services and its HTTP clients.</summary>
    public WebApplicationFactory<TEntryPoint> Factory { get; } = factory ?? throw new ArgumentNullException(nameof(factory));

    /// <summary>Waits until the background work is done, then stops the copy.</summary>
    /// <returns>A task representing the stop.</returns>
    /// <exception cref="TimeoutException">Names the work still claimed at the end of the timeout. The copy is stopped all the same.</exception>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        OpenWork open;
        try
        {
            open = await TestPolling.PollUntilAsync(
                    () => ReadOpenWorkAsync(Factory.Services),
                    static work => work is { Claimed.Count: 0, IsAnyDue: false },
                    _timeout,
                    TimeSpan.FromMilliseconds(100))
                .ConfigureAwait(false);
        }
        finally
        {
            await Factory.DisposeAsync().ConfigureAwait(false);
        }

        if (open.Claimed.Count > 0)
        {
            throw new TimeoutException(
                $"The second copy of the host was stopped although this work was still claimed after {_timeout}: {string.Join("; ", open.Claimed)}.");
        }
    }

    private static async Task<OpenWork> ReadOpenWorkAsync(IServiceProvider services)
    {
        var open = new OpenWork();
        IHostedService[] running = [.. services.GetServices<IHostedService>()];

        if (running.OfType<OutboxProcessor>().Any())
        {
            var settings = services.GetRequiredService<IOptions<OutboxSettings>>().Value;
            await AddFromEverySourceAsync(services, open, settings.DataSource, settings.DatabaseName, "outbox", static (context, now) =>
                context.Set<OutboxMessage>().AsNoTracking()
                    .Where(m => m.ProcessedOn == null && m.DeadLetteredOn == null && (m.LockedUntil >= now || m.OccurredOn <= now))
                    .Select(m => new OpenRow(m.Id, m.EventType, m.LockedUntil))).ConfigureAwait(false);
        }

        if (running.OfType<InternalCommandProcessor>().Any())
        {
            var settings = services.GetRequiredService<IOptions<InternalCommandsSettings>>().Value;
            await AddFromEverySourceAsync(services, open, settings.DataSource, settings.DatabaseName, "internal command", static (context, now) =>
                context.Set<InternalCommandMessage>().AsNoTracking()
                    .Where(c => c.ProcessedOn == null && c.DeadLetteredOn == null && (c.ClaimedUntil >= now || c.ScheduledOn <= now))
                    .Select(c => new OpenRow(c.Id, c.CommandType, c.ClaimedUntil))).ConfigureAwait(false);
        }

        return open;
    }

    /// <summary>Reads one queue in every database the copy drains it in, on the clock the copy claims by.</summary>
    private static async Task AddFromEverySourceAsync(
        IServiceProvider services,
        OpenWork open,
        DataSource homeEngine,
        string homeDatabaseName,
        string queue,
        Func<ApplicationDbContext, DateTime, IQueryable<OpenRow>> openRows)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        foreach (var target in services.GetRequiredService<FrameworkTableTargets>().Relational(homeEngine, homeDatabaseName))
        {
            using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(target);
            var context = scope.ServiceProvider.GetRequiredService<IDbContextFactory>().GetDbContext(target.Source);

            // A source no entity is stored in may have no database at all, and then nothing is claimed in it.
            if (!await context.Database.CanConnectAsync().ConfigureAwait(false))
            {
                continue;
            }

            foreach (var row in await openRows(context, now).ToListAsync().ConfigureAwait(false))
            {
                if (row.ClaimedUntil >= now)
                {
                    open.Claimed.Add(string.Create(
                        CultureInfo.InvariantCulture,
                        $"{queue} {row.Name} ({row.Id}) in {target}, until {row.ClaimedUntil:O}"));
                }
                else
                {
                    open.IsAnyDue = true;
                }
            }
        }
    }

    private sealed record OpenRow(Guid Id, string Name, DateTime? ClaimedUntil);

    /// <summary>What one look at the queues found.</summary>
    private sealed class OpenWork
    {
        public List<string> Claimed { get; } = [];

        public bool IsAnyDue { get; set; }
    }
}
