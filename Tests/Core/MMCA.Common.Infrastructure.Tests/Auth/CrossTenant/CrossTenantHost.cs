using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.EmailConfirmation;
using MMCA.Common.Application.Auth.SignInLinks;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Infrastructure.Auth;
using MMCA.Common.Infrastructure.Persistence.DbContexts;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.Shared.ValueObjects.Contact;
using Moq;
using IDbContextFactory = MMCA.Common.Infrastructure.Persistence.DbContexts.Factory.IDbContextFactory;

namespace MMCA.Common.Infrastructure.Tests.Auth.CrossTenant;

/// <summary>
/// An app with two tenants over real SQLite databases, composed through the registrations an app uses,
/// with one cache for both tenants as one host (or one Redis) has. Only the opening of a session is a
/// stand-in, which records the account it was asked for. Each call is one request in one tenant.
/// </summary>
internal sealed class CrossTenantHost : IAsyncDisposable
{
    public const string Acme = "acme";
    public const string Globex = "globex";
    private const string FirstPassword = "First-Password1!";

    private static readonly DataSourceKey Source = DataSourceKey.Default(DataSource.Sqlite);

    private readonly List<SqliteConnection> _keepAlive = [];
    private readonly List<UserIdentifierType> _signedIn = [];
    private ServiceProvider _services = null!;

    private CrossTenantHost()
    {
    }

    /// <summary>The accounts a session was opened for, in order.</summary>
    public IReadOnlyList<UserIdentifierType> SignedIn => _signedIn;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Starts the app.</summary>
    /// <param name="ownDatabases">Whether each tenant has a database of its own, where account ids start at 1 again.</param>
    public static async Task<CrossTenantHost> StartAsync(bool ownDatabases)
    {
        var host = new CrossTenantHost();
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ConnectionStrings:SqliteConnectionString"] = await host.NewDatabaseAsync(),
            ["RefreshSessions:Enabled"] = "true",
            ["MessageBus:EnableOutbox"] = "false",
            ["Authentication:SignInLinks:Enabled"] = "true",
            ["Tenancy:Enabled"] = "true",
        };
        string?[] databases = [null];
        if (ownDatabases)
        {
            values[$"Tenancy:Tenants:{Acme}:DataSources:Default:SqliteConnectionString"] = await host.NewDatabaseAsync();
            values[$"Tenancy:Tenants:{Globex}:DataSources:Default:SqliteConnectionString"] = await host.NewDatabaseAsync();
            databases = [null, Acme, Globex];
        }

        host._services = host.Compose(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        foreach (var tenant in databases)
        {
            await host.InAsync(tenant, sp => Context(sp).Database.EnsureCreatedAsync(Ct));
        }

        return host;
    }

    public Task<UserIdentifierType> AddUserAsync(string tenant, string email, bool confirmed) => InAsync(tenant, async sp =>
    {
        var (hash, salt) = sp.GetRequiredService<IPasswordHasher>().HashPassword(FirstPassword);
        var user = new CrossTenantUser { Id = 0, Email = Email.Create(email).Value!, PasswordHash = hash, PasswordSalt = salt, IsEmailConfirmed = confirmed };
        var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
        await unitOfWork.GetRepository<CrossTenantUser, UserIdentifierType>().AddAsync(user, Ct);
        await unitOfWork.SaveChangesAsync(Ct);
        return user.Id;
    });

    public async Task<IReadOnlyList<string>> EmailsAsync(string tenant) =>
        [.. (await UsersAsync(tenant)).Select(u => u.Email.Value)];

    public async Task<bool> PasswordIsAsync(string tenant, string email, string password)
    {
        var user = (await UsersAsync(tenant)).Single(u => u.Email.Value == email);
        return _services.GetRequiredService<IPasswordHasher>().VerifyPassword(password, user.PasswordHash, user.PasswordSalt);
    }

    public Task<string> IssueResetAsync(string tenant, string email, UserIdentifierType userId) => InAsync(tenant, async sp =>
        (await sp.GetRequiredService<IPasswordResetTokenService>().IssueAsync(email, userId, Ct)).Value!);

    public Task<string> IssueConfirmationAsync(string tenant, string email, UserIdentifierType userId) => InAsync(tenant, async sp =>
        (await sp.GetRequiredService<IEmailConfirmationTokenService>().IssueAsync(email, userId, Ct)).Value!);

    public Task<string> IssueSignInLinkAsync(string tenant, string email) => InAsync(tenant, async sp =>
        (await sp.GetRequiredService<ISignInLinkTokenService>().IssueAsync(email, SignInLinkPurpose.SignIn, cancellationToken: Ct)).Value!);

    public Task<string> IssueInviteAsync(string tenant, string email) => InAsync(tenant, async sp =>
        (await sp.GetRequiredService<ISignInLinkTokenService>().IssueAsync(
            email, SignInLinkPurpose.Invite, new SignInLinkProfile("Ana", "Invited"), Ct)).Value!);

    public Task<Result> ResetAsync(string tenant, string email, string token, string newPassword) => InAsync(tenant, sp =>
        sp.GetRequiredService<CrossTenantResetHandler>().HandleAsync(
            new CrossTenantResetCommand(new ResetPasswordRequest(email, token, newPassword)), Ct));

    public Task<Result> ConfirmAsync(string tenant, string email, string token, string newPassword) => InAsync(tenant, sp =>
        sp.GetRequiredService<CrossTenantConfirmHandler>().HandleAsync(
            new CrossTenantConfirmCommand(new ConfirmEmailRequest(email, token) { NewPassword = newPassword }), Ct));

    public Task<Result<AuthenticationResponse>> RedeemAsync(string tenant, string email, string token) => InAsync(tenant, sp =>
        sp.GetRequiredService<CrossTenantRedeemHandler>().HandleAsync(
            new CrossTenantRedeemCommand(new RedeemSignInLinkRequest(email, token)), Ct));

    /// <summary>Runs one call of the sign-in protection in <paramref name="tenant"/>.</summary>
    /// <typeparam name="T">What the call answers.</typeparam>
    /// <param name="tenant">The tenant of the request.</param>
    /// <param name="call">The call to make.</param>
    public Task<T> ProtectionAsync<T>(string tenant, Func<ILoginProtectionService, Task<T>> call) =>
        InAsync(tenant, sp => call(sp.GetRequiredService<ILoginProtectionService>()));

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        foreach (var connection in _keepAlive)
        {
            await connection.DisposeAsync();
        }
    }

    private static ApplicationDbContext Context(IServiceProvider services) =>
        services.GetRequiredService<IDbContextFactory>().GetDbContext(Source);

    private Task<List<CrossTenantUser>> UsersAsync(string tenant) => InAsync(tenant, sp =>
        Context(sp).Set<CrossTenantUser>().AsNoTracking().OrderBy(u => u.Id).ToListAsync(Ct));

    private async Task<T> InAsync<T>(string? tenant, Func<IServiceProvider, Task<T>> request)
    {
        await using var scope = _services.CreateAsyncScope();
        if (tenant is not null)
        {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(tenant);
        }

        return await request(scope.ServiceProvider);
    }

    private ServiceProvider Compose(IConfiguration configuration)
    {
        var authentication = new Mock<IAuthenticationService>();
        authentication
            .Setup(a => a.SignInVerifiedEmailOwnerAsync(
                It.IsAny<UserIdentifierType>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<UserIdentifierType, string?, string?, CancellationToken>((id, _, _, _) => _signedIn.Add(id))
            .ReturnsAsync(Result.Success(new AuthenticationResponse("access", "refresh", DateTime.UtcNow)));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(configuration);
        services.AddSingleton<IPasswordHasher, PasswordHasher>();
        services.AddSingleton(authentication.Object);
        services.AddApplication();
        services.AddInfrastructure(configuration);
        services.AddMultiTenancy(configuration);
        services.AddEmailConfirmation(configuration);
        services.AddSignInLinks(configuration);
        services.AddSingleton<IEntityConfigurationAssemblyProvider, OneConfiguration>();
        services.AddScoped<CrossTenantResetHandler>();
        services.AddScoped<CrossTenantConfirmHandler>();
        services.AddScoped<CrossTenantRedeemHandler>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private async Task<string> NewDatabaseAsync()
    {
        var connectionString = $"Data Source=cross-tenant-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(Ct);
        _keepAlive.Add(connection);
        return connectionString;
    }

    /// <summary>Offers the one entity configuration of these tests, not the others this test assembly declares.</summary>
    private sealed class OneConfiguration : IEntityConfigurationAssemblyProvider
    {
        private static readonly Assembly[] Assemblies = [new ConfigurationAssembly()];

        public IReadOnlyList<Assembly> GetConfigurationAssemblies() => Assemblies;

        private sealed class ConfigurationAssembly : Assembly
        {
            public override IEnumerable<TypeInfo> DefinedTypes => [typeof(CrossTenantUserConfiguration).GetTypeInfo()];

            public override Type[] GetTypes() => [typeof(CrossTenantUserConfiguration)];
        }
    }
}
