using System.Reflection;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MMCA.Common.Application;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Interfaces.Navigation;
using MMCA.Common.Application.Services.Navigation;
using MMCA.Common.Domain.Attributes;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.Navigation;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Persistence.Navigation;

/// <summary>
/// Tests for the internal <c>NavigationPopulatorStartupValidator</c>: a navigation the data source
/// cannot include (cross-database, or a target this host does not map) fails host start unless a
/// populator handles it, while same-database navigations, the shape every ADC and Store navigation
/// has, never trip it.
/// <para>
/// The fixture configurations implement <see cref="IEntityTypeConfigurationBase{TEntity, TIdentifierType}"/>
/// directly, without an engine base class: the real registry skips them (no engine attribute) and no
/// engine's model applies them, so they cannot leak into the other tests that scan this assembly.
/// Which database each fixture entity lives in is decided by the map handed to the fake registry.
/// </para>
/// </summary>
public sealed class NavigationPopulatorStartupValidatorTests
{
    private static readonly DataSourceKey Sales = new(DataSource.SQLServer, "Sales");
    private static readonly DataSourceKey Crm = new(DataSource.SQLServer, "Crm");

    [Fact]
    public async Task SameDatabaseNavigations_PassWithTheNullDefault_AndResolveNoPopulator()
    {
        var sut = CreateSut(Map(order: Sales, customer: Sales, line: Sales), services => services.AddApplication());

        (await sut.FindUncoveredNavigationsAsync()).Should().BeEmpty(
            "a navigation EF Core can include needs no populator, which is every ADC and Store navigation today");
    }

    [Fact]
    public async Task CrossDatabaseNavigations_LeftOnTheNullDefault_AreReportedByEntityAndNavigation()
    {
        var sut = CreateSut(Map(order: Sales, customer: Crm, line: Crm), services => services.AddApplication());

        (await sut.FindUncoveredNavigationsAsync()).Should().Equal(
            $"{typeof(PopulatorOrder).FullName}.{nameof(PopulatorOrder.Customer)} -> {typeof(PopulatorCustomer).FullName}",
            $"{typeof(PopulatorOrder).FullName}.{nameof(PopulatorOrder.Lines)} -> {typeof(PopulatorLine).FullName}");
    }

    [Fact]
    public async Task ATargetThisHostDoesNotMap_IsUnsupported_AndReported()
    {
        // Customer is absent from the map: this host has no configuration for it, so EF Core cannot
        // include it and only a populator could load it.
        var map = new Dictionary<string, DataSourceKey>(StringComparer.Ordinal)
        {
            [typeof(PopulatorOrder).FullName!] = Sales,
            [typeof(PopulatorLine).FullName!] = Sales,
        };
        var sut = CreateSut(map, services => services.AddApplication());

        (await sut.FindUncoveredNavigationsAsync()).Should().ContainSingle()
            .Which.Should().Contain($".{nameof(PopulatorOrder.Customer)} -> ");
    }

    [Fact]
    public async Task ADeclarativePopulator_CoversOnlyTheNavigationsItsDescriptorsName()
    {
        var sut = CreateSut(
            Map(order: Sales, customer: Crm, line: Crm),
            services =>
            {
                services.AddApplication();
                services.AddScoped<INavigationPopulator<PopulatorOrder>>(_ => new DeclarativeNavigationPopulator<PopulatorOrder>(
                    Mock.Of<IUnitOfWork>(),
                    [Descriptor(nameof(PopulatorOrder.Customer), requiresChildren: false)],
                    NullLogger<DeclarativeNavigationPopulator<PopulatorOrder>>.Instance));
            });

        (await sut.FindUncoveredNavigationsAsync()).Should().ContainSingle()
            .Which.Should().Contain($".{nameof(PopulatorOrder.Lines)} -> ");
    }

    [Fact]
    public async Task AHandWrittenPopulatorThatDeclaresNoCoverage_IsTrusted()
    {
        var sut = CreateSut(
            Map(order: Sales, customer: Crm, line: Crm),
            services =>
            {
                services.AddApplication();
                services.AddScoped<INavigationPopulator<PopulatorOrder>, HandWrittenOrderPopulator>();
            });

        (await sut.FindUncoveredNavigationsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AHostWithNoPopulatorRegistrationAtAll_ReportsEveryUnsupportedNavigation()
    {
        var sut = CreateSut(Map(order: Sales, customer: Crm, line: Crm), _ => { });

        (await sut.FindUncoveredNavigationsAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task StartAsync_FailsTheHost_NamingTheEntityAndNavigation()
    {
        var sut = CreateSut(Map(order: Sales, customer: Crm, line: Sales), services => services.AddApplication());

        var start = () => sut.StartAsync(CancellationToken.None);

        (await start.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain($"{typeof(PopulatorOrder).FullName}.{nameof(PopulatorOrder.Customer)}")
            .And.NotContain($".{nameof(PopulatorOrder.Lines)} ");
    }

    [Fact]
    public async Task StartAsync_Completes_WhenEveryNavigationIsIncludable()
    {
        var sut = CreateSut(Map(order: Sales, customer: Sales, line: Sales), services => services.AddApplication());

        var startAndStop = async () =>
        {
            await sut.StartAsync(CancellationToken.None);
            await sut.StopAsync(CancellationToken.None);
        };

        await startAndStop.Should().NotThrowAsync();
    }

    [Fact]
    public void AddInfrastructure_RegistersTheValidatorAsOneHostedService()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddInfrastructure(configuration);
        services.AddInfrastructure(configuration);

        services.Count(d => d.ServiceType == typeof(IHostedService)
                && d.ImplementationType == typeof(NavigationPopulatorStartupValidator))
            .Should().Be(1);
    }

    private static Dictionary<string, DataSourceKey> Map(DataSourceKey order, DataSourceKey customer, DataSourceKey line) =>
        new(StringComparer.Ordinal)
        {
            [typeof(PopulatorOrder).FullName!] = order,
            [typeof(PopulatorCustomer).FullName!] = customer,
            [typeof(PopulatorLine).FullName!] = line,
        };

    private static NavigationPopulatorStartupValidator CreateSut(
        Dictionary<string, DataSourceKey> map,
        Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        register(services);
        var provider = services.BuildServiceProvider();

        var registry = new MapRegistry(map);
        return new NavigationPopulatorStartupValidator(
            new TestAssemblyProvider(),
            registry,
            new DataSourceService(registry),
            provider.GetRequiredService<IServiceScopeFactory>());
    }

    private static INavigationDescriptor<PopulatorOrder> Descriptor(string propertyName, bool requiresChildren)
    {
        var descriptor = new Mock<INavigationDescriptor<PopulatorOrder>>();
        descriptor.Setup(d => d.PropertyName).Returns(propertyName);
        descriptor.Setup(d => d.RequiresChildren).Returns(requiresChildren);
        return descriptor.Object;
    }

    // ── Fixture entities and configurations ──
    public sealed class PopulatorOrder : AuditableBaseEntity<int>
    {
        [Navigation]
        public PopulatorCustomer? Customer { get; set; }

        [Navigation(IsCollection = true)]
        public ICollection<PopulatorLine> Lines { get; set; } = [];
    }

    public sealed class PopulatorCustomer : AuditableBaseEntity<int>;

    public sealed class PopulatorLine : AuditableBaseEntity<int>;

    public sealed class PopulatorOrderConfiguration : IEntityTypeConfigurationBase<PopulatorOrder, int>
    {
        public void Configure(EntityTypeBuilder<PopulatorOrder> builder)
        {
        }
    }

    public sealed class PopulatorCustomerConfiguration : IEntityTypeConfigurationBase<PopulatorCustomer, int>
    {
        public void Configure(EntityTypeBuilder<PopulatorCustomer> builder)
        {
        }
    }

    public sealed class PopulatorLineConfiguration : IEntityTypeConfigurationBase<PopulatorLine, int>
    {
        public void Configure(EntityTypeBuilder<PopulatorLine> builder)
        {
        }
    }

    private sealed class HandWrittenOrderPopulator : INavigationPopulator<PopulatorOrder>
    {
        public Task PopulateAsync(
            IReadOnlyCollection<PopulatorOrder> entities,
            NavigationMetadata navigationMetadata,
            bool includeFKs,
            bool includeChildren,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TestAssemblyProvider : IEntityConfigurationAssemblyProvider
    {
        public IReadOnlyList<Assembly> GetConfigurationAssemblies() => [typeof(NavigationPopulatorStartupValidatorTests).Assembly];
    }

    private sealed class MapRegistry(Dictionary<string, DataSourceKey> map) : IEntityDataSourceRegistry
    {
        public DataSourceKey GetDataSourceKey(Type entityType) => map[entityType.FullName!];

        public DataSourceKey GetDataSourceKey(string entityFullName) => map[entityFullName];

        public bool TryGetDataSourceKey(string entityFullName, out DataSourceKey key) => map.TryGetValue(entityFullName, out key);

        public IReadOnlyCollection<DataSourceKey> GetPhysicalSourcesInUse() => [.. map.Values.Distinct()];
    }
}
