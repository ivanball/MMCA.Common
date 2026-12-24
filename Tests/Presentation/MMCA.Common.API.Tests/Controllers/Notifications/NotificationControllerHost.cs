using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.API.Authorization;
using MMCA.Common.API.Notifications;
using MMCA.Common.API.Startup;
using MMCA.Common.API.Startup.Endpoints;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Shared.Notifications;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Notifications;

/// <summary>
/// Boots an in-memory host over the real <c>AddAPI</c> composition with the framework's own controllers
/// discovered the way a service host discovers them (<c>MMCA.Common.API</c> as an application part) and
/// the push notification feature on, so the only difference between two hosts is which services they
/// registered, and when. The controllers of this test assembly are left out.
/// </summary>
internal static class NotificationControllerHost
{
    /// <summary>The request header that signs a caller in; a request without it is anonymous.</summary>
    public const string UserHeader = "X-Test-User";

    /// <summary>The signed-in caller's id.</summary>
    public const int UserId = 42;

    private const string ManagerRole = "NotificationManager";

    /// <summary>
    /// Creates and starts a host. The caller owns the returned application and must dispose it.
    /// </summary>
    /// <param name="beforeApi">Registrations the host makes before <c>AddAPI</c>.</param>
    /// <param name="afterApi">Registrations the host makes after every framework call, just before it is built.</param>
    public static async Task<WebApplication> CreateAsync(
        Action<IServiceCollection>? beforeApi = null,
        Action<IServiceCollection>? afterApi = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development,
        });

        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"FeatureManagement:{NotificationFeatures.PushNotifications}"] = "true",
        });

        beforeApi?.Invoke(builder.Services);

        builder.Services.AddAPI();
        builder.Services.AddCommonExceptionHandlers();
        builder.Services.AddCommonApiVersioning();
        builder.Services.AddOpenApi();
        builder.Services.AddCommonOpenApi();
        builder.Services
            .AddAuthentication(HeaderAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, HeaderAuthenticationHandler>(HeaderAuthenticationHandler.SchemeName, configureOptions: null);
        builder.Services.AddAuthorizationPolicies();
        builder.Services.AddPermissions(grants => grants.Grant(ManagerRole, NotificationPermissions.Manage));
        builder.Services.AddSingleton(Mock.Of<ICurrentUserService>(user => user.UserId == UserId));
        builder.Services.AddControllers()
            .AddNotificationControllers()
            .ConfigureApplicationPartManager(manager =>
            {
                foreach (var part in manager.ApplicationParts
                    .OfType<AssemblyPart>()
                    .Where(part => part.Assembly == typeof(NotificationControllerHost).Assembly)
                    .ToList())
                {
                    manager.ApplicationParts.Remove(part);
                }
            });

        afterApi?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapCommonOpenApi();
        await app.StartAsync(TestContext.Current.CancellationToken);

        return app;
    }

    /// <summary>The route templates of every endpoint the host maps, without a leading slash.</summary>
    /// <param name="app">The started host.</param>
    public static IReadOnlyList<string> Routes(WebApplication app) =>
        [
            .. app.Services.GetRequiredService<EndpointDataSource>().Endpoints
                .OfType<RouteEndpoint>()
                .Select(endpoint => (endpoint.RoutePattern.RawText ?? string.Empty).TrimStart('/'))
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];

    /// <summary>Signs in a caller whose request carries <see cref="UserHeader"/>.</summary>
    private sealed class HeaderAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "HeaderTest";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var user = Request.Headers[UserHeader].ToString();
            if (user.Length == 0)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Name, user),
                    new Claim(ClaimTypes.Role, ManagerRole),
                ],
                SchemeName);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}
