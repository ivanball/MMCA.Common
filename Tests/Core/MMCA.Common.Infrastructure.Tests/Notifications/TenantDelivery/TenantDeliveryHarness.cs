using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Notifications.Push;
using MMCA.Common.Infrastructure.Persistence.Tenancy;
using MMCA.Common.Infrastructure.Tests.Context;
using MMCA.Common.Shared.Auth;
using Moq;

namespace MMCA.Common.Infrastructure.Tests.Notifications.TenantDelivery;

/// <summary>
/// Builds the three live-delivery pieces (the user id provider, the push sender and the hub) the way
/// the container does, through <see cref="ActivatorUtilities"/>, so the tests keep compiling and
/// keep composing whatever optional dependency an implementation adds. Each piece sees the lifetime
/// it has in production: the id provider is a singleton built from the ROOT provider (scope
/// validation on, so it cannot read a scoped tenant), the sender is built inside a scope whose
/// <see cref="ITenantContext"/> is the sending tenant, and the hub is built inside a scope whose
/// tenant is NOT resolved, because SignalR opens a fresh scope per hub invocation that never sees
/// the HTTP request's tenant. The connection's tenant is therefore the claim on its principal.
/// </summary>
internal sealed class TenantDeliveryHarness : IAsyncDisposable
{
    internal const string DefaultClaimType = "tenant_id";

    private readonly List<TestConnectionContext> _connections = [];
    private readonly List<IAsyncDisposable> _disposables = [];
    private readonly ServiceProvider _root;
    private readonly IChannelJoinAuthorizer? _joinAuthorizer;

    internal TenantDeliveryHarness(
        string? sendingTenant = null,
        string claimType = DefaultClaimType,
        int maxConnectionsPerUser = 0,
        string? channelKeyPattern = null,
        IChannelJoinAuthorizer? joinAuthorizer = null)
    {
        _joinAuthorizer = joinAuthorizer;
        HubClients.Setup(c => c.User(It.IsAny<string>())).Returns(ClientProxy.Object);
        HubClients.Setup(c => c.Users(It.IsAny<IReadOnlyList<string>>())).Returns(ClientProxy.Object);
        HubClients.Setup(c => c.All).Returns(ClientProxy.Object);
        HubClients.Setup(c => c.Group(It.IsAny<string>())).Returns(ClientProxy.Object);
        HubClients.Setup(c => c.Groups(It.IsAny<IReadOnlyList<string>>())).Returns(ClientProxy.Object);
        HubContext.Setup(h => h.Clients).Returns(HubClients.Object);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOptions<TenancySettings>>(Options.Create(new TenancySettings { Enabled = true, ClaimType = claimType }));
        services.AddSingleton<IOptions<PushNotificationSettings>>(Options.Create(channelKeyPattern is null
            ? new PushNotificationSettings { MaxConnectionsPerUser = maxConnectionsPerUser }
            : new PushNotificationSettings { MaxConnectionsPerUser = maxConnectionsPerUser, ChannelKeyPattern = channelKeyPattern }));
        services.AddSingleton(HubContext.Object);
        SendingTenant = sendingTenant;
        services.AddScoped<ITenantContext>(_ => new FixedTenantContext(SendingTenant));

        _root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    internal string? SendingTenant { get; }

    internal Mock<IHubContext<NotificationHub>> HubContext { get; } = new();

    internal Mock<IHubClients> HubClients { get; } = new();

    internal Mock<IClientProxy> ClientProxy { get; } = new();

    /// <summary>The id provider, built from the root provider as the singleton it is registered as.</summary>
    internal IUserIdProvider CreateUserIdProvider() =>
        ActivatorUtilities.CreateInstance<ClaimBasedUserIdProvider>(_root);

    /// <summary>The sender, built inside a scope resolved to <see cref="SendingTenant"/>.</summary>
    internal SignalRPushNotificationSender CreateSender()
    {
        var scope = _root.CreateAsyncScope();
        _disposables.Add(scope);
        return ActivatorUtilities.CreateInstance<SignalRPushNotificationSender>(scope.ServiceProvider);
    }

    /// <summary>
    /// A hub for one connection of <paramref name="userId"/> carrying <paramref name="tenantClaim"/>
    /// (none when null), with <see cref="HubCallerContext.UserIdentifier"/> set to what the real id
    /// provider gives that connection, exactly as SignalR sets it.
    /// </summary>
    internal (NotificationHub Hub, Mock<IGroupManager> Groups, string ConnectionId) CreateHubConnection(
        string userId,
        string? tenantClaim,
        string? claimType = null)
    {
        var principal = Principal(userId, tenantClaim, claimType ?? DefaultClaimType);
        var connectionId = Guid.NewGuid().ToString("N");

        var context = new Mock<HubCallerContext>();
        context.SetupGet(c => c.ConnectionId).Returns(connectionId);
        context.SetupGet(c => c.User).Returns(principal);
        context.SetupGet(c => c.UserIdentifier).Returns(CreateUserIdProvider().GetUserId(Connection(principal)));
        context.SetupGet(c => c.Items).Returns(new Dictionary<object, object?>());
        context.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);

        var groups = new Mock<IGroupManager>();

        // The hub's scope: a fresh one per invocation, with no tenant resolved.
        var hubServices = new ServiceCollection();
        if (_joinAuthorizer is not null)
        {
            hubServices.AddSingleton(_joinAuthorizer);
        }

        var hubProvider = hubServices
            .AddLogging()
            .AddSingleton(_root.GetRequiredService<IOptions<TenancySettings>>())
            .AddSingleton(_root.GetRequiredService<IOptions<PushNotificationSettings>>())
            .AddScoped<ITenantContext>(_ => new FixedTenantContext(null))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        _disposables.Add(hubProvider);
        var hubScope = hubProvider.CreateAsyncScope();
        _disposables.Add(hubScope);

        var hub = ActivatorUtilities.CreateInstance<NotificationHub>(hubScope.ServiceProvider);
        hub.Groups = groups.Object;
        hub.Context = context.Object;

        return (hub, groups, connectionId);
    }

    /// <summary>What the real id provider gives a connection of <paramref name="userId"/> with that tenant claim.</summary>
    internal string? IdentifierOf(string userId, string? tenantClaim, string? claimType = null) =>
        CreateUserIdProvider().GetUserId(Connection(Principal(userId, tenantClaim, claimType ?? DefaultClaimType)));

    internal HubConnectionContext Connection(ClaimsPrincipal principal)
    {
        var connection = new TestConnectionContext(principal);
        _connections.Add(connection);
        return new HubConnectionContext(
            connection,
            new HubConnectionContextOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) },
            NullLoggerFactory.Instance);
    }

    internal static ClaimsPrincipal Principal(string userId, string? tenantClaim, string claimType = DefaultClaimType)
    {
        List<Claim> claims = [new Claim(AuthClaimTypes.Subject, userId)];
        if (tenantClaim is not null)
        {
            claims.Add(new Claim(claimType, tenantClaim));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "TestAuth"));
    }

    /// <summary>Every user identifier the sender handed to <c>Clients.User</c> or <c>Clients.Users</c>.</summary>
    internal List<string> TargetedUsers()
    {
        List<string> targeted = [];
        foreach (var invocation in HubClients.Invocations)
        {
            if (invocation.Method.Name == nameof(IHubClients.User))
            {
                targeted.Add((string)invocation.Arguments[0]!);
            }
            else if (invocation.Method.Name == nameof(IHubClients.Users))
            {
                targeted.AddRange((IReadOnlyList<string>)invocation.Arguments[0]!);
            }
        }

        return targeted;
    }

    /// <summary>Every group the sender sent to through <c>Clients.Group</c> or <c>Clients.Groups</c>.</summary>
    internal List<string> TargetedGroups()
    {
        List<string> targeted = [];
        foreach (var invocation in HubClients.Invocations)
        {
            if (invocation.Method.Name == nameof(IHubClients.Group))
            {
                targeted.Add((string)invocation.Arguments[0]!);
            }
            else if (invocation.Method.Name == nameof(IHubClients.Groups))
            {
                targeted.AddRange((IReadOnlyList<string>)invocation.Arguments[0]!);
            }
        }

        return targeted;
    }

    /// <summary>Whether the sender reached for <c>Clients.All</c>.</summary>
    internal bool TouchedAll() =>
        HubClients.Invocations.Any(i => i.Method.Name == "get_" + nameof(IHubClients.All));

    /// <summary>The groups a hub's connection was added to.</summary>
    internal static List<string> GroupsJoined(Mock<IGroupManager> groups, string connectionId)
    {
        List<string> joined = [];
        foreach (var invocation in groups.Invocations)
        {
            if (invocation.Method.Name == nameof(IGroupManager.AddToGroupAsync)
                && (string?)invocation.Arguments[0] == connectionId)
            {
                joined.Add((string)invocation.Arguments[1]!);
            }
        }

        return joined;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _connections)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }

        for (var i = _disposables.Count - 1; i >= 0; i--)
        {
            await _disposables[i].DisposeAsync().ConfigureAwait(false);
        }

        await _root.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>A tenant context fixed at construction: resolved to the tenant given, or unresolved for null.</summary>
    internal sealed class FixedTenantContext(string? tenantId) : ITenantContext
    {
        public string? TenantId { get; } = tenantId;

        public bool IsResolved => TenantId is not null;

        public bool IsAllTenants => false;

        public void SetTenant(string tenantId) =>
            throw new NotSupportedException("The test fixes the tenant at construction.");

        public void SetAllTenants() =>
            throw new NotSupportedException("The test fixes the tenant at construction.");
    }
}
