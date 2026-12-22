using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.FeatureManagement;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Events;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Infrastructure.Persistence.DbContexts.Factory;
using MMCA.Common.Shared.Abstractions;
using RabbitMQ.Client.Exceptions;

namespace MMCA.Common.Infrastructure.RabbitMq.Tests.Caching;

/// <summary>
/// The whole road from another service's event to a fresh read, over a REAL RabbitMQ: a publishing host's
/// event bus writes its outbox, its outbox processor publishes to the broker, the consuming host's receiver
/// runs the consumer, the consumer stores a row and evicts through <see cref="IEntityCacheInvalidator"/>,
/// and the next query through the consuming host's full decorator pipeline (query caching on) reads the row
/// from the registered repository.
/// <para>
/// The in-process twin (<c>ConsumerCacheEvictionHostTests</c> in the unit tier) calls the consumer by hand,
/// wraps the handler in the caching decorator by hand and stands in for the repository. What only this
/// composition can show is that the tenant a query was cached under is still the consumer scope's tenant
/// after the outbox row and the broker headers, and that the pipeline's caching decorator is the one evicted.
/// </para>
/// </summary>
public sealed class ConsumerCacheEvictionRabbitMqTests(RabbitMqBrokerFixture fixture) : IClassFixture<RabbitMqBrokerFixture>, IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private readonly DirectoryInfo _databases = Directory.CreateTempSubdirectory("mmca-cache-eviction-");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null)]
    [InlineData("acme")]
    public async Task AnEventFromAnotherService_EvictsTheCachedRead_SoTheNextQueryReturnsTheNewRow(string? tenantId)
    {
        var handled = new BookPublishedHandled();
        using var catalog = await StartHostAsync("catalog", handled, consumes: true);
        using var publisher = await StartHostAsync("publisher", new BookPublishedHandled(), consumes: false);
        await WaitUntilConsumingAsync(QueueName("catalog"));

        await AddBookAsync(catalog, tenantId, 1, "Atlas");
        (await QueryTitlesAsync(catalog, tenantId)).Should().Equal("Atlas");

        // Written behind the cache: only a read served from the cache still misses it.
        await AddBookAsync(catalog, tenantId, 2, "Bestiary");
        (await QueryTitlesAsync(catalog, tenantId)).Should().Equal(
            ["Atlas"], "the pipeline caches the read, and without that the eviction below would prove nothing");

        await using (var scope = InTenant(publisher, tenantId))
        {
            await scope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new BookPublished(3, "Codex"), Ct);
        }

        (await handled.WaitAsync(Timeout, Ct)).Should().Be(3);
        (await QueryTitlesAsync(catalog, tenantId)).Should().Equal(
            ["Atlas", "Bestiary", "Codex"], "the consumer evicted the cached read after storing the row");

        await catalog.StopAsync(Ct);
        await publisher.StopAsync(Ct);
    }

    public void Dispose() => _databases.Delete(recursive: true);

    private static async Task<IReadOnlyList<string>> QueryTitlesAsync(IHost host, string? tenantId)
    {
        await using var scope = InTenant(host, tenantId);
        var result = await scope.ServiceProvider
            .GetRequiredService<IQueryHandler<GetBookTitlesQuery, Result<IReadOnlyList<string>>>>()
            .HandleAsync(new GetBookTitlesQuery(), Ct);

        result.IsSuccess.Should().BeTrue();
        return result.Value!;
    }

    private static async Task AddBookAsync(IHost host, string? tenantId, int id, string title)
    {
        await using var scope = InTenant(host, tenantId);
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.GetRepository<CatalogBook, int>().AddAsync(new CatalogBook { Id = id, Title = title }, Ct);
        await unitOfWork.SaveChangesAsync(Ct);
    }

    /// <summary>A scope of the host resolved to <paramref name="tenantId"/>, or left unresolved for null.</summary>
    private static AsyncServiceScope InTenant(IHost host, string? tenantId)
    {
        var scope = host.Services.CreateAsyncScope();
        if (tenantId is not null)
        {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(tenantId);
        }

        return scope;
    }

    private string QueueName(string service) => $"{service}-{_suffix}";

    /// <summary>
    /// A service host with its own database and in-process cache, composed as an app composes one. The two
    /// hosts share only the broker and the application namespace.
    /// </summary>
    private async Task<IHost> StartHostAsync(string service, BookPublishedHandled handled, bool consumes)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Application:Namespace"] = $"proof-{_suffix}",
            ["ConnectionStrings:SqliteConnectionString"] = $"Data Source={Path.Combine(_databases.FullName, service + ".db")};Pooling=False",
            ["MessageBus:Provider"] = "RabbitMq",
            ["MessageBus:ConnectionString"] = fixture.ConnectionString,
            ["MessageBus:QueueName"] = QueueName(service),
            ["Outbox:DataSource"] = "Sqlite",
            ["Outbox:PollingIntervalSeconds"] = "1",
        });

        builder.Services.AddLogging();
        builder.Services.AddFeatureManagement();
        builder.Services.AddSingleton(handled);
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddEntityConfigurationAssembly(typeof(CatalogBook).Assembly);
        builder.Services.AddBrokerMessaging(builder.Configuration, consumers =>
        {
            if (consumes)
            {
                consumers.RegisterIntegrationEventConsumer<BookPublished>();
            }
        });
        builder.Services.AddMmcaApplicationPipeline(pipeline => pipeline
            .Register(static services => services.AddQueryCaching())
            .ScanModule<CatalogBook>());

        var host = builder.Build();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IDbContextFactory>().EnsureCreatedAsync(Ct);
        }

        await host.StartAsync(Ct);
        return host;
    }

    // The receiver binds its exchanges before it consumes, so a consumer on the queue means an event
    // published from now on is not lost.
    private async Task WaitUntilConsumingAsync(string queue)
    {
        var deadline = DateTimeOffset.UtcNow + Timeout;
        while (await CountConsumersAsync(queue) == 0)
        {
            DateTimeOffset.UtcNow.Should().BeBefore(deadline, "the receiver should consume its queue");
            await Task.Delay(50, Ct);
        }
    }

    private async Task<uint> CountConsumersAsync(string queue)
    {
        await using var channel = await fixture.Probe.CreateChannelAsync(cancellationToken: Ct);
        try
        {
            return (await channel.QueueDeclarePassiveAsync(queue, Ct)).ConsumerCount;
        }
        catch (OperationInterruptedException)
        {
            return 0;
        }
    }
}
