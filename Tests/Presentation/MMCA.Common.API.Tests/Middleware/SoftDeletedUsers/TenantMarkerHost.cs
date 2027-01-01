using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Middleware;
using MMCA.Common.Application;
using MMCA.Common.Application.Auth.MachineClients;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Auth.SoftDeletedUsers;
using MMCA.Common.Application.Auth.ViewAs;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Auth.MachineClients;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Infrastructure;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.Shared.ValueObjects.Contact;
using Moq;

namespace MMCA.Common.API.Tests.Middleware.SoftDeletedUsers;

/// <summary>
/// An Identity service and a service without the accounts, sharing one cache, composed through the
/// registrations an app uses. Acme and Globex each have their own accounts database; Initech and Hooli
/// share the main one. Every account in these tests has the id 1.
/// </summary>
internal sealed class TenantMarkerHost : IAsyncDisposable
{
    public const string Acme = "acme";
    public const string Globex = "globex";
    public const string Initech = "initech";
    public const string Hooli = "hooli";
    public const UserIdentifierType UserId = 1;
    private const string Secret = "a-client-secret";

    private readonly Mock<ISoftDeletedUserValidator> _accounts = new();
    private readonly MachineClient _client =
        MachineClient.Create("client", UserId, MachineClientSecret.Hash(Secret), null, DateTime.UtcNow).Value!;

    private readonly ServiceProvider _identity;
    private readonly ServiceProvider _otherService;
    private Claim[] _minted = [];

    public TenantMarkerHost()
    {
        _identity = ComposeIdentity();

        // It knows nothing of tenants: what it is told is in the token.
        _otherService = new ServiceCollection()
            .AddSingleton(_identity.GetRequiredService<ICacheService>())
            .BuildServiceProvider();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public Task LockAsync(string? tenant) =>
        InIdentityAsync(tenant, sp => sp.GetRequiredService<ISoftDeletedUserMarkerWriter>().MarkDeletedAsync(UserId, Ct));

    public Task UnlockAsync(string? tenant) =>
        InIdentityAsync(tenant, sp => sp.GetRequiredService<ISoftDeletedUserMarkerWriter>().ClearMarkerAsync(UserId, Ct));

    public Task RevokeMachineClientAsync(string tenant) =>
        InIdentityAsync(tenant, sp => sp.GetRequiredService<IMachineClientService>().RevokeAsync(_client.Id, Ct));

    public void AccountIsDeletedInTheDatabase() =>
        _accounts.Setup(a => a.IsUserSoftDeletedAsync(UserId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

    public Task<Claim[]> SignInAsync(string tenant) => MintAsync(tenant, sp =>
    {
        sp.GetRequiredService<IAuthSessionIssuer>().TokenService.GenerateAccessToken(UserId, "a@example.com", "User", "A");
        return Task.CompletedTask;
    });

    public Task<Claim[]> ViewAsAsync(string tenant) => MintAsync(tenant, sp =>
        sp.GetRequiredService<IViewAsService>().StartAsync(2, UserId, "support case", Ct));

    public Task<Claim[]> MachineTokenAsync(string tenant) => MintAsync(tenant, sp =>
        sp.GetRequiredService<IMachineClientService>().IssueTokenAsync(
            MachineClientService.ClientCredentialsGrantType, _client.Id.ToString(), Secret, Ct));

    /// <summary>Whether the service without the accounts lets a request with this token through.</summary>
    /// <param name="token">The token's claims.</param>
    public Task<bool> OtherServiceAllowsAsync(Claim[] token) => AllowsAsync(_otherService, token);

    /// <summary>Whether the Identity service lets a request with this token through.</summary>
    /// <param name="tenant">The tenant of the request.</param>
    /// <param name="token">The token's claims.</param>
    public async Task<bool> IdentityAllowsAsync(string tenant, Claim[] token)
    {
        var allowed = false;
        await InIdentityAsync(tenant, async sp => allowed = await AllowsAsync(sp, token));
        return allowed;
    }

    public async ValueTask DisposeAsync()
    {
        await _otherService.DisposeAsync();
        await _identity.DisposeAsync();
    }

    private static async Task<bool> AllowsAsync(IServiceProvider services, Claim[] token)
    {
        var allowed = false;
        var middleware = new SoftDeletedUserMiddleware(_ =>
        {
            allowed = true;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(token, "Bearer")),
        };

        await middleware.InvokeAsync(
            http,
            Mock.Of<ICurrentUserService>(u => u.UserId == UserId),
            services.GetRequiredService<ICacheService>(),
            NullLogger<SoftDeletedUserMiddleware>.Instance);
        return allowed;
    }

    private async Task<Claim[]> MintAsync(string tenant, Func<IServiceProvider, Task> mint)
    {
        _minted = [];
        await InIdentityAsync(tenant, mint);
        return _minted;
    }

    private async Task InIdentityAsync(string? tenant, Func<IServiceProvider, Task> request)
    {
        await using var scope = _identity.CreateAsyncScope();
        if (tenant is not null)
        {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(tenant);
        }

        await request(scope.ServiceProvider);
    }

    private ServiceProvider ComposeIdentity()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ConnectionStrings:SqliteConnectionString"] = "Data Source=:memory:",
            ["Tenancy:Enabled"] = "true",
            [$"Tenancy:Tenants:{Acme}:DataSources:Default:SqliteConnectionString"] = "Data Source=acme;Mode=Memory",
            [$"Tenancy:Tenants:{Globex}:DataSources:Default:SqliteConnectionString"] = "Data Source=globex;Mode=Memory",
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(Signer());
        services.AddSingleton(_accounts.Object);
        services.AddApplication();
        services.AddInfrastructure(configuration);
        services.AddMultiTenancy(configuration);
        services.AddMachineClients(configuration);
        services.AddSingleton(Options.Create(new MachineClientSettings { Enabled = true }));
        services.AddSingleton<IEntityConfigurationAssemblyProvider, OneConfiguration>();
        services.AddSingleton(Mock.Of<IPermissionRegistry>(r => r.GetPermissions(It.IsAny<string>()) == new HashSet<string>()));
        services.AddSingleton(Mock.Of<IViewAsGrantStore>());
        services.AddSingleton(Mock.Of<IViewAsSubjectResolver>(s =>
            s.FindAsync(UserId, It.IsAny<CancellationToken>()) == Task.FromResult<ViewAsSubject?>(new ViewAsSubject(UserId, "a@example.com", "User", "A", false))));
        services.AddSingleton(Mock.Of<IMachineClientStore>(s =>
            s.FindAsync(_client.Id, It.IsAny<CancellationToken>()) == Task.FromResult<MachineClient?>(_client)));
        services.AddSingleton(Mock.Of<IServiceAccountProvisioner>(p =>
            p.FindAsync(UserId, It.IsAny<CancellationToken>()) == Task.FromResult<ServiceAccount?>(new ServiceAccount(UserId, "client", "c@example.com", "User"))));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>A signer that keeps the claims it was asked to put in the token.</summary>
    private ITokenService Signer()
    {
        var signer = new Mock<ITokenService>();
        signer.SetupGet(s => s.AccessTokenLifetime).Returns(TimeSpan.FromMinutes(15));
        signer.Setup(s => s.GenerateAccessToken(
                UserId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<Claim>?>()))
            .Callback((UserIdentifierType _, string _, string _, string _, IEnumerable<Claim>? claims) => _minted = [.. claims ?? []])
            .Returns("token");
        signer.Setup(s => s.GenerateShortLivedAccessToken(
                UserId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<Claim>?>(), It.IsAny<TimeSpan>()))
            .Callback((UserIdentifierType _, string _, string _, string _, IEnumerable<Claim>? claims, TimeSpan _) => _minted = [.. claims ?? []])
            .Returns("token");
        return signer.Object;
    }

    /// <summary>Offers the one account entity of this host.</summary>
    private sealed class OneConfiguration : IEntityConfigurationAssemblyProvider
    {
        private static readonly Assembly[] Assemblies = [new ConfigurationAssembly()];

        public IReadOnlyList<Assembly> GetConfigurationAssemblies() => Assemblies;

        private sealed class ConfigurationAssembly : Assembly
        {
            public override Type[] GetTypes() => [typeof(MarkerAccountConfiguration<MarkerAccount>)];
        }
    }
}

/// <summary>The account entity of the Identity service.</summary>
public sealed class MarkerAccount : AuditableAggregateRootEntity<UserIdentifierType>, IEmailIdentifiedUser
{
    public Email Email { get; set; } = null!;
}

/// <summary>
/// Puts the accounts in the default data source, which Acme and Globex override. Generic, so that the
/// other tests, which scan this assembly for configurations, do not map the account.
/// </summary>
/// <typeparam name="TAccount">The account entity.</typeparam>
[UseDatabase("Default")]
internal sealed class MarkerAccountConfiguration<TAccount> : EntityTypeConfigurationSqlite<TAccount, UserIdentifierType>
    where TAccount : AuditableAggregateRootEntity<UserIdentifierType>;
