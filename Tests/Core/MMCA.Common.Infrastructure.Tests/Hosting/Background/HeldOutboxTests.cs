using System.Reflection;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Messaging;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Hosting.Background;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.Scheduling;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Hosting.Background;

/// <summary>
/// The outbox processor under a hold: it opens no database, so no row is claimed or
/// charged, and the same running processor delivers the row once the hold ends.
/// </summary>
public sealed class HeldOutboxTests : IDisposable
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly SqliteConnection _connection;
    private readonly HeldOutboxContext _context;
    private readonly Mock<IDomainEventDispatcher> _dispatcher = new();
    private readonly Mock<IDbContextFactory> _contexts = new();
    private readonly ServiceProvider _contextServices;

    public HeldOutboxTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var contextServices = new ServiceCollection();
        contextServices.AddSingleton<TimeProvider>(_clock);
        contextServices.AddSingleton(new AuditSaveChangesInterceptor(_clock));
        contextServices.AddSingleton(new DomainEventSaveChangesInterceptor(
            _dispatcher.Object, NullLogger<DomainEventSaveChangesInterceptor>.Instance, Mock.Of<IOutboxSignal>(), timeProvider: _clock));
        contextServices.AddSingleton<IEntityDataSourceRegistry>(new EmptyEntityDataSourceRegistry());
        _contextServices = contextServices.BuildServiceProvider();
        _context = new HeldOutboxContext(
            new DbContextOptionsBuilder<HeldOutboxContext>().UseSqlite(_connection).ConfigureLoggingCacheTime(TimeSpan.Zero).Options,
            _contextServices,
            Mock.Of<IEntityConfigurationAssemblyProvider>(p => p.GetConfigurationAssemblies() == Array.Empty<Assembly>()));
        _context.Database.EnsureCreated();

        _contexts.Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>())).Returns(_context);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _context.Dispose();
        _contextServices.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task WhileHeld_NoRowIsTouched_AndAfterwardsItIsDeliveredWithoutARestart()
    {
        var hold = new HoldSwitch(BackgroundWorkKinds.Outbox);
        await SeedAsync();
        using var processor = CreateProcessor(hold);

        await HeldLoop.StartAndAskAsync(processor, _clock, hold);

        _contexts.Invocations.Should().BeEmpty("a held outbox reads and writes nothing");
        var held = await ReadAsync();
        held.ProcessedOn.Should().BeNull();
        held.RetryCount.Should().Be(0);
        held.LockedUntil.Should().BeNull();
        held.LockToken.Should().BeNull();
        _dispatcher.Verify(d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()), Times.Never);

        hold.Held = BackgroundWorkKinds.All & ~BackgroundWorkKinds.Outbox;
        await HeldLoop.UntilAskedAsync(_clock, hold, 2);
        await processor.StopAsync(Ct);

        (await ReadAsync()).ProcessedOn.Should().NotBeNull("the running processor goes on when its kind is released, whatever else is held");
        _dispatcher.Verify(d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AHoldThatCannotBeRead_Holds()
    {
        var hold = new HoldSwitch { Failure = new InvalidOperationException("the mark could not be read") };
        await SeedAsync();
        using var processor = CreateProcessor(hold);

        await HeldLoop.StartAndAskAsync(processor, _clock, hold);

        _contexts.Invocations.Should().BeEmpty("an unreadable hold must not release the outbox");
        hold.Failure = null;
        await HeldLoop.UntilAskedAsync(_clock, hold, 2);
        await processor.StopAsync(Ct);
        (await ReadAsync()).ProcessedOn.Should().NotBeNull();
    }

    [Fact]
    public async Task TheDefaultHold_AddsNoStatementToACycle()
    {
        await SeedAsync();
        using var without = CreateProcessor(hold: null);
        IReadOnlyList<string> expected;
        using (var recorder = new EfCommandRecorder(_context))
        {
            await without.StartAsync(Ct);
            await FakeClockLoop.AdvanceUntilAsync(_clock, TimeSpan.FromSeconds(5), WhenDispatched());
            await without.StopAsync(Ct);
            expected = recorder.Commands;
        }

        await _context.Set<OutboxMessage>().ExecuteDeleteAsync(Ct);
        await SeedAsync();
        using var with = CreateProcessor(new ConfiguredBackgroundWorkHold(
            Mock.Of<IOptionsMonitor<BackgroundWorkSettings>>(m => m.CurrentValue == new BackgroundWorkSettings())));
        using var second = new EfCommandRecorder(_context);
        await with.StartAsync(Ct);
        await FakeClockLoop.AdvanceUntilAsync(_clock, TimeSpan.FromSeconds(5), WhenDispatched());
        await with.StopAsync(Ct);

        // The loop may have polled once more in one of the two runs; the statements of the shared part are the same.
        var compared = Math.Min(expected.Count, second.Commands.Count);
        compared.Should().BeGreaterThan(1);
        second.Commands.Take(compared).Should().Equal(expected.Take(compared));
    }

    private Task WhenDispatched()
    {
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _dispatcher
            .Setup(d => d.DispatchAsync(It.IsAny<IEnumerable<IDomainEvent>>(), It.IsAny<CancellationToken>()))
            .Callback(() => dispatched.TrySetResult())
            .Returns(Task.CompletedTask);
        return dispatched.Task;
    }

    private OutboxProcessor CreateProcessor(IBackgroundWorkHold? hold)
    {
        var signal = new Mock<IOutboxSignal>();
        signal.Setup(s => s.WaitAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns<TimeSpan, CancellationToken>((wait, token) => Task.Delay(wait, _clock, token));
        var services = new ServiceCollection();
        services.AddSingleton(_contexts.Object);
        services.AddSingleton(_dispatcher.Object);
        services.AddSingleton(Mock.Of<IMessageBus>());
        if (hold is not null)
        {
            services.AddSingleton(hold);
        }

        return new OutboxProcessor(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OutboxProcessor>.Instance,
            Options.Create(new OutboxSettings { DataSource = DataSource.Sqlite }),
            signal.Object,
            new FrameworkTableTargets(new EmptyEntityDataSourceRegistry(), new DefaultDataSourceResolver()),
            _clock);
    }

    private async Task SeedAsync()
    {
        _context.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = typeof(HeldEvent).AssemblyQualifiedName!,
            Payload = """{"DateOccurred":"2000-01-01T00:00:00Z"}""",
            OccurredOn = _clock.GetUtcNow().UtcDateTime.AddMinutes(-15),
        });
        await _context.SaveChangesAsync(Ct);
        _context.ChangeTracker.Clear();
    }

    private Task<OutboxMessage> ReadAsync() => _context.Set<OutboxMessage>().AsNoTracking().SingleAsync(Ct);

    public sealed class HeldEvent : IDomainEvent
    {
        public DateTime DateOccurred { get; init; }

        public Guid MessageId { get; init; } = Guid.NewGuid();
    }

    private sealed class HeldOutboxContext(
        DbContextOptions options,
        IServiceProvider serviceProvider,
        IEntityConfigurationAssemblyProvider assemblyProvider)
        : ApplicationDbContext(options, serviceProvider, assemblyProvider, TestPhysicalDataSources.Sqlite())
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<OutboxMessage>(entity =>
            {
                entity.ToTable("OutboxMessages");
                entity.HasKey(e => e.Id);
                entity.Property(e => e.EventType).IsRequired().HasMaxLength(500);
                entity.Property(e => e.Payload).IsRequired();
                entity.Property(e => e.LastError).HasMaxLength(4000);
            });
    }
}
