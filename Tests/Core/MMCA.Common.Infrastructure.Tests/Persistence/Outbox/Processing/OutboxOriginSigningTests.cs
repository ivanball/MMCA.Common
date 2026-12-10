using System.Reflection;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Messaging;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.Interceptors;
using MMCA.Common.Infrastructure.Persistence.Outbox;
using MMCA.Common.Infrastructure.Persistence.Outbox.Administration;
using MMCA.Common.Infrastructure.Persistence.Outbox.Processing;
using MMCA.Common.Infrastructure.Tests.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Tests.Persistence.InternalCommands;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Outbox.Processing;

/// <summary>
/// STRIDE-S-001/T-001 on the outbox hop: the save that adds an outbox row signs its origin, the
/// processor restores a verified row's user and tenant before publishing it, and a row altered or
/// inserted in the table directly is published with no user and no tenant once signing is enforced.
/// </summary>
public sealed class OutboxOriginSigningTests : IDisposable
{
    private static readonly OutboxOrigin Admin42 = new(42, "Admin", "[\"orders.write\"]", "tenant-a", "corr-1");

    private readonly SqliteConnection _connection;
    private readonly List<IDisposable> _disposables = [];
    private readonly CapturingMessageBus _messageBus = new();

    public OutboxOriginSigningTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
    }

    public void Dispose()
    {
        foreach (var disposable in Enumerable.Reverse(_disposables))
        {
            disposable.Dispose();
        }

        _connection.Dispose();
    }

    [Fact]
    public async Task ARowTheApplicationWrites_IsSigned_AndPublishesAsItsUser()
    {
        var signer = Signer();
        var context = Context(signer);
        var row = Seed(context, Admin42);

        var stored = await context.Set<OutboxMessage>().AsNoTracking().SingleAsync(m => m.Id == row.Id, TestContext.Current.CancellationToken);
        OriginClaims.Parse(stored.UserPermissions).Signature.Should().StartWith("v1.a.");

        await Processor(context, signer).ProcessPendingMessagesAsync(CancellationToken.None);

        var observed = _messageBus.Observations.Should().ContainSingle().Subject;
        observed.UserId.Should().Be(42);
        observed.TenantId.Should().Be("tenant-a");
    }

    [Fact]
    public async Task ARowWhoseTenantWasAlteredInTheTable_PublishesWithNoUserAndNoTenant()
    {
        var signer = Signer();
        var context = Context(signer);
        var row = Seed(context, Admin42);
        await context.Set<OutboxMessage>().Where(m => m.Id == row.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.TenantId, "tenant-b"), TestContext.Current.CancellationToken);

        await Processor(context, signer).ProcessPendingMessagesAsync(CancellationToken.None);

        var observed = _messageBus.Observations.Should().ContainSingle().Subject;
        observed.UserId.Should().BeNull("an altered origin must never publish as the identity it claims");
        observed.TenantId.Should().BeNull();
        observed.CorrelationId.Should().Be("corr-1", "the correlation id carries no authority and still links the trace");
    }

    [Fact]
    public async Task AnUnsignedRowInsertedDirectly_PublishesWithNoUserUnderEnforcement()
    {
        var signer = Signer();
        Seed(Context(signer: null), Admin42);

        await Processor(Context(signer), signer).ProcessPendingMessagesAsync(CancellationToken.None);

        _messageBus.Observations.Should().ContainSingle().Which.UserId.Should().BeNull();
    }

    private static OriginSigner Signer() =>
        new(Options.Create(OriginSignerTests.Settings()), TimeProvider.System, new RecordingLogger<OriginSigner>());

    private static OutboxMessage Seed(SigningTestDbContext context, OutboxOrigin origin)
    {
        var row = OutboxMessage.FromDomainEvent(
            new SignedTestEvent { DateOccurred = DateTime.UtcNow.AddMinutes(-5) },
            origin);
        context.Set<OutboxMessage>().Add(row);
        context.SaveChanges();
        context.ChangeTracker.Clear();
        return row;
    }

    private SigningTestDbContext Context(OriginSigner? signer)
    {
        var dispatcher = Mock.Of<IDomainEventDispatcher>();
        var services = new ServiceCollection();
        services.AddSingleton(new AuditSaveChangesInterceptor(TimeProvider.System));
        services.AddSingleton(new DomainEventSaveChangesInterceptor(
            dispatcher, NullLogger<DomainEventSaveChangesInterceptor>.Instance, Mock.Of<IOutboxSignal>(), timeProvider: TimeProvider.System));
        services.AddSingleton<IEntityDataSourceRegistry>(new EmptyEntityDataSourceRegistry());
        if (signer is not null)
        {
            services.AddSingleton(new OriginSigningSaveChangesInterceptor(signer));
        }

        var provider = services.BuildServiceProvider();
        var context = new SigningTestDbContext(
            new DbContextOptionsBuilder<SigningTestDbContext>().UseSqlite(_connection).Options,
            provider,
            Mock.Of<IEntityConfigurationAssemblyProvider>(p => p.GetConfigurationAssemblies() == Array.Empty<Assembly>()));
        context.Database.EnsureCreated();
        _disposables.Add(provider);
        _disposables.Add(context);
        return context;
    }

    private OutboxProcessor Processor(SigningTestDbContext context, OriginSigner signer)
    {
        var dbContextFactory = new Mock<IDbContextFactory>();
        dbContextFactory.Setup(f => f.GetDbContext(It.IsAny<DataSourceKey>())).Returns(context);

        var services = new ServiceCollection();
        services.AddSingleton(dbContextFactory.Object);
        services.AddSingleton(Mock.Of<IDomainEventDispatcher>());
        services.AddSingleton(signer);
        services.AddScoped<IMessageBus>(sp =>
        {
            _messageBus.Scope = sp;
            return _messageBus;
        });
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddScoped<ICorrelationContext, CorrelationContext>();
        services.AddScoped<ScopedUserOverride>();
        services.AddScoped<ICurrentUserService>(sp => new ImpersonatingCurrentUserService(
            new AnonymousCurrentUserService(),
            sp.GetRequiredService<ScopedUserOverride>()));
        var provider = services.BuildServiceProvider();
        _disposables.Add(provider);

        var registry = new Mock<IEntityDataSourceRegistry>();
        registry.Setup(r => r.GetPhysicalSourcesInUse()).Returns([]);
        var resolver = new Mock<IDataSourceResolver>();
        resolver
            .Setup(r => r.ResolveLogical(It.IsAny<DataSource>(), It.IsAny<string>()))
            .Returns((DataSource engine, string _) => DataSourceKey.Default(engine));

        var processor = new OutboxProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OutboxProcessor>.Instance,
            Options.Create(new OutboxSettings { ProcessingDelaySeconds = 0 }),
            Mock.Of<IOutboxSignal>(),
            new FrameworkTableTargets(registry.Object, resolver.Object),
            timeProvider: TimeProvider.System);
        _disposables.Add(processor);
        return processor;
    }

    /// <summary>An integration event, so the row routes through <see cref="IMessageBus"/>.</summary>
    public sealed class SignedTestEvent : IIntegrationEvent
    {
        public DateTime DateOccurred { get; init; }

        public Guid MessageId { get; init; } = Guid.NewGuid();
    }

    private sealed record Observation(string? TenantId, string? CorrelationId, int? UserId);

    private sealed class CapturingMessageBus : IMessageBus
    {
        public IServiceProvider? Scope { get; set; }

        public List<Observation> Observations { get; } = [];

        public Task PublishAsync(IIntegrationEvent integrationEvent, CancellationToken cancellationToken = default)
        {
            Observations.Add(new Observation(
                Scope!.GetRequiredService<ITenantContext>().TenantId,
                Scope!.GetRequiredService<ICorrelationContext>().CorrelationId,
                Scope!.GetRequiredService<ICurrentUserService>().UserId));
            return Task.CompletedTask;
        }

        public async Task PublishAsync(IEnumerable<IIntegrationEvent> integrationEvents, CancellationToken cancellationToken = default)
        {
            foreach (var integrationEvent in integrationEvents)
            {
                await PublishAsync(integrationEvent, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>A SQLite context mapping only the outbox table.</summary>
    private sealed class SigningTestDbContext(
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
