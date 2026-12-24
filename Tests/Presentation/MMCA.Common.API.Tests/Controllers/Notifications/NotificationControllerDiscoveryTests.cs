using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Application.Notifications.PushNotifications.UseCases.GetHistory;
using MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.GetInbox;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.GetUnreadCount;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.MarkAllRead;
using MMCA.Common.Application.Notifications.UserNotifications.UseCases.MarkRead;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Infrastructure.Notifications.Push;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Notifications.PushNotifications;
using MMCA.Common.Shared.Notifications.UserNotifications;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Notifications;

/// <summary>
/// The framework's notification controllers exist only in a host that registered the services they
/// take: the inbox needs its four handlers, the sender's side its send and history handlers, the
/// device registrations an <see cref="IPushDeviceRegistrar"/>. Without them the routes answer 404 to
/// everyone and are absent from the endpoint list and the OpenAPI document. What counts is what the
/// host holds when it is built, never the order of the calls.
/// </summary>
public sealed class NotificationControllerDiscoveryTests
{
    private const string InboxRoute = "Notifications/Inbox";
    private const string NotificationsRoute = "Notifications";
    private const string DevicesRoute = "Notifications/Devices";

    private static readonly string[] InboxRoutes =
    [
        InboxRoute,
        "Notifications/Inbox/unread-count",
        "Notifications/Inbox/{id:int}/read",
        "Notifications/Inbox/read-all",
    ];

    public static TheoryData<string, string, bool> EveryRoute()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var signedIn in new[] { true, false })
        {
            data.Add("GET", "/Notifications/Inbox", signedIn);
            data.Add("GET", "/Notifications/Inbox/unread-count", signedIn);
            data.Add("PUT", "/Notifications/Inbox/7/read", signedIn);
            data.Add("PUT", "/Notifications/Inbox/read-all", signedIn);
            data.Add("GET", "/Notifications", signedIn);
            data.Add("POST", "/Notifications", signedIn);
            data.Add("PUT", "/Notifications/Devices", signedIn);
            data.Add("DELETE", "/Notifications/Devices/device-1", signedIn);
        }

        return data;
    }

    // -- A host without the services --
    [Theory]
    [MemberData(nameof(EveryRoute))]
    public async Task HostWithoutTheServices_AnswersNotFound(string method, string path, bool signedIn)
    {
        await using var app = await NotificationControllerHost.CreateAsync();

        using var response = await SendAsync(app, method, path, signedIn);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, "this host has no notifications to serve");
    }

    [Fact]
    public async Task HostWithoutTheServices_MapsNoNotificationEndpoint()
    {
        await using var app = await NotificationControllerHost.CreateAsync();

        NotificationControllerHost.Routes(app).Should().NotContain(
            route => route.StartsWith(NotificationsRoute, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task HostWithoutTheServices_LeavesNotificationsOutOfTheOpenApiDocument()
    {
        await using var app = await NotificationControllerHost.CreateAsync();

        var paths = await OpenApiPathsAsync(app);

        paths.Should().NotContain(path => path.StartsWith("/Notifications", StringComparison.OrdinalIgnoreCase));
    }

    // -- A host with the services, whatever the order of the calls --
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostWithTheServices_ServesTheInbox(bool registeredBeforeApi)
    {
        await using var app = await CreateFullHostAsync(registeredBeforeApi);

        using var signedIn = await SendAsync(app, "GET", "/Notifications/Inbox/unread-count", signedIn: true);
        using var anonymous = await SendAsync(app, "GET", "/Notifications/Inbox/unread-count", signedIn: false);

        signedIn.StatusCode.Should().Be(HttpStatusCode.OK);
        (await signedIn.Content.ReadFromJsonAsync<int>(TestContext.Current.CancellationToken)).Should().Be(3);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the endpoint exists and asks for a caller");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostWithTheServices_MapsAndDocumentsEveryNotificationRoute(bool registeredBeforeApi)
    {
        await using var app = await CreateFullHostAsync(registeredBeforeApi);

        NotificationControllerHost.Routes(app).Should().Contain(
            [.. InboxRoutes, NotificationsRoute, DevicesRoute, "Notifications/Devices/{installationId}"]);
        (await OpenApiPathsAsync(app)).Should().Contain(["/Notifications/Inbox", "/Notifications", "/Notifications/Devices"]);
    }

    // -- Each controller is decided by its own services --
    [Fact]
    public async Task HostWithTheInboxHandlersOnly_ServesTheInboxOnly()
    {
        await using var app = await NotificationControllerHost.CreateAsync(afterApi: AddInboxHandlers);

        var routes = NotificationControllerHost.Routes(app);

        routes.Should().Contain(InboxRoutes);
        routes.Should().NotContain(NotificationsRoute).And.NotContain(DevicesRoute);
    }

    [Fact]
    public async Task HostWithTheSenderHandlersOnly_ServesTheSendersSideOnly()
    {
        await using var app = await NotificationControllerHost.CreateAsync(afterApi: AddSenderHandlers);

        var routes = NotificationControllerHost.Routes(app);

        routes.Should().Contain(NotificationsRoute);
        routes.Should().NotContain(InboxRoutes).And.NotContain(DevicesRoute);
    }

    [Fact]
    public async Task HostWithADeviceRegistrarOnly_ServesTheDeviceRegistrationsOnly()
    {
        // The inert registrar AddInfrastructure registers: clients may call the devices endpoints of
        // such a host unconditionally, so it counts as registered.
        await using var app = await NotificationControllerHost.CreateAsync(
            afterApi: services => services.AddTransient<IPushDeviceRegistrar, NullPushDeviceRegistrar>());

        using var response = await SendAsync(app, "DELETE", "/Notifications/Devices/device-1", signedIn: true);
        var routes = NotificationControllerHost.Routes(app);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        routes.Should().NotContain(InboxRoutes).And.NotContain(NotificationsRoute);
    }

    [Theory]
    [InlineData(typeof(IQueryHandler<GetMyNotificationsQuery, Result<PagedCollectionResult<UserNotificationDTO>>>))]
    [InlineData(typeof(IQueryHandler<GetUnreadNotificationCountQuery, Result<int>>))]
    [InlineData(typeof(ICommandHandler<MarkNotificationReadCommand, Result>))]
    [InlineData(typeof(ICommandHandler<MarkAllNotificationsReadCommand, Result>))]
    public async Task HostMissingOneInboxHandler_LeavesTheWholeInboxOut(Type missing)
    {
        // The controller takes all four, so with one missing no inbox request can be served.
        await using var app = await NotificationControllerHost.CreateAsync(afterApi: services =>
        {
            AddInboxHandlers(services);
            services.Remove(services.Single(descriptor => descriptor.ServiceType == missing));
        });

        using var response = await SendAsync(app, "GET", "/Notifications/Inbox", signedIn: true);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        NotificationControllerHost.Routes(app).Should().NotContain(InboxRoutes);
    }

    private static Task<WebApplication> CreateFullHostAsync(bool registeredBeforeApi) => registeredBeforeApi
        ? NotificationControllerHost.CreateAsync(beforeApi: AddEverything)
        : NotificationControllerHost.CreateAsync(afterApi: AddEverything);

    private static void AddEverything(IServiceCollection services)
    {
        AddInboxHandlers(services);
        AddSenderHandlers(services);
        services.AddTransient<IPushDeviceRegistrar, NullPushDeviceRegistrar>();
    }

    private static void AddInboxHandlers(IServiceCollection services)
    {
        var unreadCount = new Mock<IQueryHandler<GetUnreadNotificationCountQuery, Result<int>>>();
        unreadCount
            .Setup(handler => handler.HandleAsync(
                It.Is<GetUnreadNotificationCountQuery>(query => query.UserId == NotificationControllerHost.UserId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(3));

        services.AddScoped(_ => unreadCount.Object);
        services.AddScoped(_ => Mock.Of<IQueryHandler<GetMyNotificationsQuery, Result<PagedCollectionResult<UserNotificationDTO>>>>());
        services.AddScoped(_ => Mock.Of<ICommandHandler<MarkNotificationReadCommand, Result>>());
        services.AddScoped(_ => Mock.Of<ICommandHandler<MarkAllNotificationsReadCommand, Result>>());
    }

    private static void AddSenderHandlers(IServiceCollection services)
    {
        services.AddScoped(_ => Mock.Of<ICommandHandler<SendPushNotificationCommand, Result<PushNotificationDTO>>>());
        services.AddScoped(_ => Mock.Of<IQueryHandler<GetNotificationHistoryQuery, Result<PagedCollectionResult<PushNotificationDTO>>>>());
    }

    private static async Task<HttpResponseMessage> SendAsync(WebApplication app, string method, string path, bool signedIn)
    {
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (signedIn)
        {
            request.Headers.Add(NotificationControllerHost.UserHeader, "someone");
        }

        if (string.Equals(method, "POST", StringComparison.Ordinal))
        {
            request.Content = JsonContent.Create(new SendPushNotificationRequest("Title", "Body"));
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task<IReadOnlyList<string>> OpenApiPathsAsync(WebApplication app)
    {
        using var client = app.GetTestClient();
        var json = await client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken);

        // The document keeps no "paths" entries at all when the host maps no documented endpoint.
        return JsonNode.Parse(json)!["paths"] is JsonObject paths
            ? [.. paths.Select(path => path.Key)]
            : [];
    }
}
