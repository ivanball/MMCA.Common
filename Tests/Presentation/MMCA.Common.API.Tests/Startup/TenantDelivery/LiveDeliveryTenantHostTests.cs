using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Middleware;
using MMCA.Common.API.Startup;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Infrastructure;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Notifications;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.API.Tests.Startup.TenantDelivery;

/// <summary>
/// Item 12, host-level proof: two real SignalR clients, user 42 of acme and user 42 of globex, on one
/// in-memory host with tenancy enabled, reached over the test server's WebSocket transport (the
/// <c>NotificationHubTokenExpiryTests</c> fixture). A send or broadcast from a scope resolved to acme
/// reaches the acme client only; a send from a scope with no tenant reaches neither (the documented
/// fail-closed limit).
/// </summary>
/// <remarks>
/// <para>
/// Composition: <c>AddPushNotifications</c> (hub, sender, id provider), <c>AddMultiTenancy</c> with
/// <c>Tenancy:Enabled</c>, the framework <see cref="TenantContext"/> as the scoped tenant (what
/// <c>AddInfrastructure</c> registers), <c>MapNotificationHub()</c>, and the real
/// <see cref="TenantResolutionMiddleware"/> after authentication, so the hub request itself must
/// resolve its tenant from the claim. The one double is the authentication scheme, which issues a
/// principal with <c>sub</c> and <c>tenant_id</c> from the connection's query string in place of a JWT.
/// </para>
/// <para>
/// A negative is asserted after a positive control: SignalR writes to one connection in send order,
/// so once a later control message has arrived on a client, an earlier misrouted message would have
/// arrived before it.
/// </para>
/// </remarks>
public sealed class LiveDeliveryTenantHostTests
{
    private const string HubPath = "/hubs/notifications";

    private static readonly TimeSpan ArrivalDeadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task SendAndBroadcast_FromAnAcmeScope_ReachTheAcmeClientOnly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var app = await StartHostAsync();
        await using var acme = await ConnectAsync(app, "42", "acme", cancellationToken);
        await using var globex = await ConnectAsync(app, "42", "globex", cancellationToken);

        await SendToUserAsync(app, "acme", 42, "acme-direct");
        await acme.WaitForAsync("acme-direct", ArrivalDeadline, cancellationToken);

        await BroadcastAsync(app, "acme", "acme-broadcast");
        await acme.WaitForAsync("acme-broadcast", ArrivalDeadline, cancellationToken);

        // Positive control for globex, sent after both acme messages.
        await SendToUserAsync(app, "globex", 42, "globex-control");
        await globex.WaitForAsync("globex-control", ArrivalDeadline, cancellationToken);

        globex.Received.Should().Equal(
            ["globex-control"],
            "acme's user 42 and globex's user 42 are different people, and acme's broadcast stays in acme");
        acme.Received.Should().Equal("acme-direct", "acme-broadcast");
    }

    [Fact]
    public async Task SendToUser_FromAScopeWithNoTenant_ReachesNeitherTenantsClient()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var app = await StartHostAsync();
        await using var acme = await ConnectAsync(app, "42", "acme", cancellationToken);
        await using var globex = await ConnectAsync(app, "42", "globex", cancellationToken);

        await SendToUserAsync(app, tenantId: null, 42, "no-tenant");

        // Positive controls, one per client, sent after the tenantless message.
        await SendToUserAsync(app, "acme", 42, "acme-control");
        await SendToUserAsync(app, "globex", 42, "globex-control");
        await acme.WaitForAsync("acme-control", ArrivalDeadline, cancellationToken);
        await globex.WaitForAsync("globex-control", ArrivalDeadline, cancellationToken);

        acme.Received.Should().Equal(["acme-control"], "a sender with no tenant fails closed on a multi-tenant host");
        globex.Received.Should().Equal(["globex-control"], "a sender with no tenant fails closed on a multi-tenant host");
    }

    private static async Task SendToUserAsync(WebApplication app, string? tenantId, int userId, string title)
    {
        await using var scope = InTenant(app, tenantId);
        await scope.ServiceProvider.GetRequiredService<IPushNotificationSender>()
            .SendToUserAsync(userId, title, "body", cancellationToken: TestContext.Current.CancellationToken);
    }

    private static async Task BroadcastAsync(WebApplication app, string tenantId, string title)
    {
        await using var scope = InTenant(app, tenantId);
        await scope.ServiceProvider.GetRequiredService<IPushNotificationSender>()
            .BroadcastAsync(title, "body", cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>A scope of the host resolved to <paramref name="tenantId"/>, or left unresolved for null.</summary>
    private static AsyncServiceScope InTenant(WebApplication app, string? tenantId)
    {
        var scope = app.Services.CreateAsyncScope();
        if (tenantId is not null)
        {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(tenantId);
        }

        return scope;
    }

    private static async Task<WebApplication> StartHostAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();

        // No log providers: a connection torn down with the host otherwise logs into a disposed logger.
        builder.Logging.ClearProviders();

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PushNotifications:Enabled"] = "true",
            ["Tenancy:Enabled"] = "true",
        });
        builder.Services
            .AddAuthentication(QueryStringIdentityHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, QueryStringIdentityHandler>(QueryStringIdentityHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddProblemDetails();
        builder.Services.TryAddScoped<ITenantContext, TenantContext>();
        builder.Services.AddMultiTenancy(builder.Configuration);
        builder.Services.AddPushNotifications(builder.Configuration);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseMiddleware<TenantResolutionMiddleware>();
        app.UseAuthorization();
        app.MapNotificationHub();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    /// <summary>
    /// Starts a real client for <paramref name="userId"/> in <paramref name="tenantId"/> and waits until
    /// the server has finished connecting it (its tenant group joined), by a round trip the hub only
    /// dispatches after <c>OnConnectedAsync</c>.
    /// </summary>
    private static async Task<LiveClient> ConnectAsync(WebApplication app, string userId, string tenantId, CancellationToken cancellationToken)
    {
        var server = app.GetTestServer();
        var query = "?user=" + Uri.EscapeDataString(userId) + "&tenant=" + Uri.EscapeDataString(tenantId);
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, HubPath.TrimStart('/') + query), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
                options.WebSocketFactory = (context, token) => ConnectWebSocketAsync(server, context.Uri, token);
            })
            .Build();

        var client = new LiveClient(connection);
        await connection.StartAsync(cancellationToken);
        await connection.InvokeAsync(NotificationHub.LeaveChannelMethod, "event:1", cancellationToken);
        return client;
    }

    private static async ValueTask<WebSocket> ConnectWebSocketAsync(TestServer server, Uri uri, CancellationToken cancellationToken) =>
        await server.CreateWebSocketClient().ConnectAsync(uri, cancellationToken);

    /// <summary>One connected client and every notification title it received, in arrival order.</summary>
    private sealed class LiveClient : IAsyncDisposable
    {
        private readonly HubConnection _connection;
        private readonly Lock _gate = new();
        private readonly List<string> _received = [];
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _arrivals = new(StringComparer.Ordinal);

        public LiveClient(HubConnection connection)
        {
            _connection = connection;
            _connection.On<string, string, Dictionary<string, string>?>(
                NotificationHub.ReceiveNotificationMethod,
                (title, _, _) =>
                {
                    lock (_gate)
                    {
                        _received.Add(title);
                    }

                    Arrival(title).TrySetResult();
                });
        }

        public IReadOnlyList<string> Received
        {
            get
            {
                lock (_gate)
                {
                    return [.. _received];
                }
            }
        }

        public async Task WaitForAsync(string title, TimeSpan timeout, CancellationToken cancellationToken)
        {
            try
            {
                await Arrival(title).Task.WaitAsync(timeout, cancellationToken);
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"'{title}' did not arrive within {timeout}; received: [{string.Join(", ", Received)}]", ex);
            }
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();

        private TaskCompletionSource Arrival(string title) =>
            _arrivals.GetOrAdd(title, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    /// <summary>Authenticates each request as the user and tenant named in its query string.</summary>
    private sealed class QueryStringIdentityHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "QueryStringIdentity";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = Request.Query["user"].ToString();
            if (string.IsNullOrEmpty(user))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            List<Claim> claims = [new Claim(AuthClaimTypes.Subject, user)];
            var tenant = Request.Query["tenant"].ToString();
            if (!string.IsNullOrEmpty(tenant))
            {
                claims.Add(new Claim("tenant_id", tenant));
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
