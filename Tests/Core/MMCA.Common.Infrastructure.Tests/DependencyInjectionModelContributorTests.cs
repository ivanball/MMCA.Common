using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Persistence.AuditTrail;
using MMCA.Common.Infrastructure.Persistence.Auth;
using MMCA.Common.Infrastructure.Persistence.DataSources;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Infrastructure.Persistence.MachineClients;
using MMCA.Common.Infrastructure.Persistence.Webhooks;
using MMCA.Common.Infrastructure.Scheduling;
using MMCA.Common.Infrastructure.Webhooks;

namespace MMCA.Common.Infrastructure.Tests;

/// <summary>
/// Every optional framework table reaches the model through a contributor its feature's own
/// <c>AddX</c> call registers (ADR-148). The model-level gates are proved per feature against built
/// models; this class proves the other half: the real registration call registers exactly one
/// contributor of the right type, as a singleton, however often a host or its modules make the call,
/// and a host that registers a feature without enabling it gets a contributor that declines.
/// </summary>
public sealed class DependencyInjectionModelContributorTests
{
    private static readonly PhysicalDataSource DefaultSource = new(
        new DataSourceKey(DataSource.SQLServer, DataSourceKey.DefaultName),
        "Server=(local);Database=model-only;",
        MigrationsAssembly: null,
        CosmosDatabaseName: string.Empty);

    /// <summary>Gets each opt-in call with the contributor it must register.</summary>
    public static TheoryData<string, Type> OptInCalls => new()
    {
        { nameof(DependencyInjection.AddScheduledJobs), typeof(ScheduledJobModelContributor) },
        { nameof(DependencyInjection.AddAuditTrail), typeof(AuditTrailModelContributor) },
        { nameof(DependencyInjection.AddMachineClients), typeof(MachineClientModelContributor) },
        { nameof(WebhookServiceCollectionExtensions.AddWebhooks), typeof(WebhookSubscriptionModelContributor) },
        { nameof(DependencyInjection.AddStoredPermissionGrants), typeof(PermissionGrantModelContributor) },
    };

    [Theory]
    [MemberData(nameof(OptInCalls))]
    public void OptInCall_MadeTwice_RegistersItsContributorOnceAsASingleton(string call, Type contributor)
    {
        var services = new ServiceCollection();

        Invoke(services, call);
        Invoke(services, call);

        services.Should().ContainSingle(d => d.ServiceType == typeof(IModelContributor)
            && d.ImplementationType == contributor
            && d.Lifetime == ServiceLifetime.Singleton);
    }

    [Theory]
    [InlineData(typeof(RefreshSessionModelContributor))]
    [InlineData(typeof(ViewAsGrantModelContributor))]
    [InlineData(typeof(PasskeyCredentialModelContributor))]
    public void AddInfrastructure_MadeTwice_RegistersTheIdentityTableContributorsOnce(Type contributor)
    {
        // These three tables' settings are bound by AddInfrastructure itself (the passkey settings by the
        // opt-in package, whose layer cannot reach this one), so the contributors ride on it too.
        var services = new ServiceCollection();
        var configuration = Configuration([]);

        services.AddInfrastructure(configuration);
        services.AddInfrastructure(configuration);

        services.Should().ContainSingle(d => d.ServiceType == typeof(IModelContributor)
            && d.ImplementationType == contributor
            && d.Lifetime == ServiceLifetime.Singleton);
    }

    [Fact]
    public void FeaturesRegisteredButNotEnabled_NoContributorAppliesToTheDefaultSource()
    {
        // Registering a feature is not turning it on: a host that ships the calls with every flag off
        // keeps exactly the base model, so its next migration carries no optional table. (The stored
        // permission grants are the exception by design: that call IS the opt-in, so it is left out.)
        var services = new ServiceCollection();
        var configuration = Configuration(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Server=test;Database=test",
            ["Jwt:SecretForKey"] = "dGVzdGtleXRoYXRpc2xvbmdlbm91Z2hmb3JiYXNlNjQ=",
            ["Jwt:Issuer"] = "https://test",
            ["Jwt:Audience"] = "test",
        });
        services.AddInfrastructure(configuration);
        services.AddScheduledJobs(configuration);
        services.AddAuditTrail(configuration);
        services.AddMachineClients(configuration);
        services.AddWebhooks(configuration);

        using var provider = services.BuildServiceProvider();

        provider.GetServices<IModelContributor>().Should().HaveCount(7)
            .And.OnlyContain(contributor => !contributor.AppliesTo(DefaultSource));
    }

    private static void Invoke(IServiceCollection services, string call)
    {
        var configuration = Configuration([]);
        _ = call switch
        {
            nameof(DependencyInjection.AddScheduledJobs) => services.AddScheduledJobs(configuration),
            nameof(DependencyInjection.AddAuditTrail) => services.AddAuditTrail(configuration),
            nameof(DependencyInjection.AddMachineClients) => services.AddMachineClients(configuration),
            nameof(WebhookServiceCollectionExtensions.AddWebhooks) => services.AddWebhooks(configuration),
            nameof(DependencyInjection.AddStoredPermissionGrants) => services.AddStoredPermissionGrants(configuration),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, "No such opt-in call."),
        };
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
