using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.API.Authorization;
using MMCA.Common.API.Controllers.Administration;
using MMCA.Common.API.Tests.Authorization.MultiFactor;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.Shared.Auth.Responses;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Administration.TwoFactorRemoval;

/// <summary>What one call of the removal service was asked.</summary>
internal sealed record RemovalCall(UserIdentifierType? ActorId, UserIdentifierType UserId, string? IdentityCheck);

/// <summary>Records every removal it is asked for and answers <see cref="Answer"/>.</summary>
internal sealed class RecordingRemovalService : ITwoFactorRemovalService
{
    private readonly List<RemovalCall> _calls = [];

    public Result<TwoFactorRemovalResponse> Answer { get; set; } = Result.Success(new TwoFactorRemovalResponse(PersonNotified: true));

    public IReadOnlyList<RemovalCall> Calls => _calls;

    public Task<Result<TwoFactorRemovalResponse>> RemoveAsync(
        ClaimsPrincipal actor, UserIdentifierType userId, string? identityCheck, CancellationToken cancellationToken = default)
    {
        _calls.Add(new RemovalCall(actor.GetUserId(), userId, identityCheck));
        return Task.FromResult(Answer);
    }
}

/// <summary>
/// A real ASP.NET Core host over <see cref="UsersAdminControllerBase{TUserDto}"/>: MVC routing, model
/// binding and filters, the framework's permission policies, and a header authentication scheme.
/// </summary>
internal sealed class TwoFactorRemovalTestHost : IAsyncDisposable
{
    public const string Route = "Admin/Users";
    public const UserIdentifierType ActorId = 7151;
    private const string Staff = "Staff";
    private const string Bystander = "Bystander";

    private readonly WebApplication _app;

    private TwoFactorRemovalTestHost(WebApplication app) => _app = app;

    /// <summary>Starts the host; a null <paramref name="removal"/> is an app that registered no removal service.</summary>
    public static async Task<TwoFactorRemovalTestHost> StartAsync(ITwoFactorRemovalService? removal)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(Mock.Of<IUserAdministrationService<TestUserDto>>());
        if (removal is not null)
        {
            builder.Services.AddSingleton(removal);
        }

        builder.Services.AddAuthentication(MultiFactorTestPrincipals.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, HeaderClaimsAuthenticationHandler>(MultiFactorTestPrincipals.SchemeName, configureOptions: null);
        builder.Services.AddAuthorizationPolicies();

        // The bystander holds another administration permission, so only the right one opens the door.
        builder.Services.AddPermissions(grants => grants
            .Grant(Staff, AdministrationPermissions.ManageUsers)
            .Grant(Bystander, AdministrationPermissions.ViewAsUsers));
        builder.Services.AddControllers().ConfigureApplicationPartManager(manager =>
        {
            for (var i = manager.FeatureProviders.Count - 1; i >= 0; i--)
            {
                if (manager.FeatureProviders[i] is IApplicationFeatureProvider<ControllerFeature>)
                {
                    manager.FeatureProviders.RemoveAt(i);
                }
            }

            manager.FeatureProviders.Add(new RoutedControllerFeatureProvider());
        });

        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync(Xunit.TestContext.Current.CancellationToken);

        return new TwoFactorRemovalTestHost(app);
    }

    /// <summary>A client signed in with <c>users:manage</c>.</summary>
    public HttpClient StaffClient() => SignedIn(Staff);

    /// <summary>A client signed in without <c>users:manage</c>.</summary>
    public HttpClient BystanderClient() => SignedIn(Bystander);

    public HttpClient AnonymousClient() => _app.GetTestClient();

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private HttpClient SignedIn(string role)
    {
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Add(
            MultiFactorTestPrincipals.ClaimsHeader,
            MultiFactorTestPrincipals.Header(
                new Claim(AuthClaimTypes.Subject, ActorId.ToString(CultureInfo.InvariantCulture)),
                MultiFactorTestPrincipals.Role(role)));
        return client;
    }

    private sealed class RoutedControllerFeatureProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(RoutedUsersAdminController).GetTypeInfo());
    }
}

// Internal so the default controller discovery of other test hosts never picks it up.
[ApiController]
[Route(TwoFactorRemovalTestHost.Route)]
internal sealed class RoutedUsersAdminController(IUserAdministrationService<TestUserDto> administration)
    : UsersAdminControllerBase<TestUserDto>(administration);
