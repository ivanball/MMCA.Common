using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Middleware;
using MMCA.Common.API.Startup;
using MMCA.Common.Application;
using MMCA.Common.Application.Auth.Sessions;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Infrastructure.Notifications;

namespace MMCA.Common.Infrastructure.Redis.Tests.LiveDelivery;

/// <summary>An RSA key pair as PEM text, the way a host's configuration carries it. Generated, never committed.</summary>
internal sealed record SigningKey(string PrivateKeyPem, string PublicKeyPem)
{
    public static SigningKey Create()
    {
        using var rsa = RSA.Create(3072);
        return new(rsa.ExportPkcs8PrivateKeyPem(), rsa.ExportSubjectPublicKeyInfoPem());
    }
}

/// <summary>
/// One replica of a multi-tenant service on its own Kestrel port, composed with <c>AddInfrastructure</c>,
/// <c>AddCommonAuthentication</c> (RS256), <c>AddMultiTenancy</c> and <c>AddPushNotifications</c>, which
/// adds the Redis backplane from the <c>redis</c> connection string. Two of these share nothing in the
/// process, so what one sends reaches the other's connections only through that Redis.
/// </summary>
internal sealed class LiveDeliveryHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private LiveDeliveryHost(WebApplication app) => _app = app;

    private Uri HubUrl => new(new Uri(_app.Urls.Single()), "hubs/notifications");

    public static async Task<LiveDeliveryHost> StartAsync(string redisConnectionString, SigningKey key, CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        // No log providers: a connection torn down with the host otherwise logs into a disposed logger.
        builder.Logging.ClearProviders();

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Application:Namespace"] = "live-delivery-proof",
            ["ConnectionStrings:redis"] = redisConnectionString,

            // Required by AddInfrastructure and never opened: nothing here reads or writes a row.
            ["ConnectionStrings:SqliteConnectionString"] = "Data Source=:memory:",
            ["Jwt:SigningAlgorithm"] = "RS256",
            ["Jwt:RsaPrivateKeyPem"] = key.PrivateKeyPem,
            ["Jwt:RsaPublicKeyPem"] = key.PublicKeyPem,
            ["Jwt:Issuer"] = "https://identity.test",
            ["Jwt:Audience"] = "mmca-api",
            ["PushNotifications:Enabled"] = "true",
            ["Tenancy:Enabled"] = "true",
        });

        builder.Services.AddProblemDetails();
        builder.Services.AddInfrastructure(builder.Configuration);
        builder.Services.AddCommonAuthentication(builder.Configuration);
        builder.Services.AddMultiTenancy(builder.Configuration);
        builder.Services.AddPushNotifications(builder.Configuration);
        builder.Services.AddMmcaApplicationPipeline();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseMiddleware<TenantResolutionMiddleware>();
        app.UseAuthorization();
        app.MapNotificationHub();
        await app.StartAsync(cancellationToken);
        return new LiveDeliveryHost(app);
    }

    /// <summary>
    /// The access token a sign-in of this user in this tenant returns: minted by the framework's session
    /// issuer in a scope resolved to the tenant, which is what puts the tenant claim in it.
    /// </summary>
    public string SignIn(string tenantId, int userId)
    {
        using var scope = InTenant(tenantId);
        var issuer = scope.ServiceProvider.GetRequiredService<IAuthSessionIssuer>();
        return issuer.MintForSession(
            Guid.NewGuid(),
            multiFactorMethod: null,
            () => issuer.TokenService.GenerateAccessToken(userId, "member@example.test", "Member", "A Member"));
    }

    public async Task SendToUserAsync(string tenantId, int userId, string title, CancellationToken cancellationToken)
    {
        await using var scope = InTenant(tenantId);
        await scope.ServiceProvider.GetRequiredService<IPushNotificationSender>()
            .SendToUserAsync(userId, title, "body", cancellationToken: cancellationToken);
    }

    public async Task BroadcastAsync(string tenantId, string title, CancellationToken cancellationToken)
    {
        await using var scope = InTenant(tenantId);
        await scope.ServiceProvider.GetRequiredService<IPushNotificationSender>()
            .BroadcastAsync(title, "body", cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Connects a client to this replica with the token in the <c>access_token</c> query parameter, as a
    /// browser does (a WebSocket upgrade carries no <c>Authorization</c> header there), and waits until the
    /// server has finished connecting it: the hub dispatches the call only after <c>OnConnectedAsync</c>.
    /// </summary>
    public async Task<LiveClient> ConnectAsync(string accessToken, CancellationToken cancellationToken)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(HubUrl, "?access_token=" + Uri.EscapeDataString(accessToken)), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
            })
            .Build();

        var client = new LiveClient(connection);
        try
        {
            await connection.StartAsync(cancellationToken);
            await connection.InvokeAsync(NotificationHub.LeaveChannelMethod, "event:1", cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private AsyncServiceScope InTenant(string tenantId)
    {
        var scope = _app.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(tenantId);
        return scope;
    }
}

/// <summary>One connected client and every notification title it received, in arrival order.</summary>
internal sealed class LiveClient : IAsyncDisposable
{
    private static readonly TimeSpan ArrivalDeadline = TimeSpan.FromSeconds(10);

    private readonly HubConnection _connection;
    private readonly ConcurrentQueue<string> _received = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _arrivals = new(StringComparer.Ordinal);

    public LiveClient(HubConnection connection)
    {
        _connection = connection;
        _connection.On<string, string, Dictionary<string, string>?>(
            NotificationHub.ReceiveNotificationMethod,
            (title, _, _) =>
            {
                _received.Enqueue(title);
                Arrival(title).TrySetResult();
            });
    }

    public IReadOnlyList<string> Received => [.. _received];

    public async Task WaitForAsync(string title, CancellationToken cancellationToken)
    {
        try
        {
            await Arrival(title).Task.WaitAsync(ArrivalDeadline, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"'{title}' did not arrive within {ArrivalDeadline}; received: [{string.Join(", ", Received)}]", ex);
        }
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private TaskCompletionSource Arrival(string title) =>
        _arrivals.GetOrAdd(title, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
}
