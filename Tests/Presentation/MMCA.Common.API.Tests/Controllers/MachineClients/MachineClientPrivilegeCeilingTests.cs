using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.MachineClients;
using MMCA.Common.Shared.Auth.Permissions;

namespace MMCA.Common.API.Tests.Controllers.MachineClients;

/// <summary>
/// Security fix 2026-12-03 items A2 and A4 at the machine-client administration endpoints. A2: creating
/// or rotating a client is refused (403, <c>UserAdministration.PrivilegeCeiling</c>, no permission named)
/// unless the caller holds every permission of the client's role, through real routing, JWT bearer
/// validation and the framework's permission registry; a caller holding them all succeeds; the roles no
/// client may hold stay refused. A4: each completed create and rotate adds exactly one
/// <c>mmca.auth.admin_action</c> measurement with the matching <c>action</c> tag, and a refused one adds
/// none.
/// </summary>
public sealed class MachineClientPrivilegeCeilingTests
{
    private const string CeilingCode = "UserAdministration.PrivilegeCeiling";

    // A role the host grants nothing, so the caller's permissions come only from its permission claims.
    private const string ClerkRole = "Clerk";

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    // -- A2: create --
    [Fact]
    public async Task Create_CallerLackingOneOfTheRolesPermissions_IsRefusedWithTheCeilingCode_AndCreatesNothing()
    {
        await using var host = await MachineClientTestHost.StartAsync();
        var caller = ClerkClient(host, AdministrationPermissions.ManageClients, MachineClientTestHost.OrdersRead);

        using var response = await caller.PostAsJsonAsync(
            new Uri(MachineClientTestHost.AdminPath, UriKind.Relative),
            new CreateMachineClientRequest("Nightly sync", MachineClientTestHost.IntegrationRole),
            Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync(Ct);
        body.Should().Contain(CeilingCode);
        body.Should().NotContain(MachineClientTestHost.OrdersWrite, "the refusal names no permission");
        host.Store.Rows.Should().BeEmpty("no client row is written");
    }

    [Fact]
    public async Task Create_CallerHoldingEveryPermissionOfTheRole_Succeeds()
    {
        await using var host = await MachineClientTestHost.StartAsync();
        var caller = ClerkClient(
            host,
            AdministrationPermissions.ManageClients,
            MachineClientTestHost.OrdersRead,
            MachineClientTestHost.OrdersWrite);

        using var response = await caller.PostAsJsonAsync(
            new Uri(MachineClientTestHost.AdminPath, UriKind.Relative),
            new CreateMachineClientRequest("Nightly sync", MachineClientTestHost.IntegrationRole),
            Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        host.Store.Rows.Should().ContainSingle();
    }

    [Theory]
    [InlineData(MachineClientTestHost.SupportRole, AdministrationPermissions.ViewAsUsers)]
    [InlineData(MachineClientTestHost.UserAdminRole, AdministrationPermissions.ManageUsers)]
    [InlineData(MachineClientTestHost.RoleAdminRole, AdministrationPermissions.ManageRoles)]
    [InlineData(MachineClientTestHost.OperatorRole, AdministrationPermissions.ManageClients)]
    public async Task Create_AForbiddenRole_IsStillRefused_EvenForACallerHoldingItsPermissions(string role, string rolePermission)
    {
        await using var host = await MachineClientTestHost.StartAsync();
        var caller = ClerkClient(
            host,
            AdministrationPermissions.ManageClients,
            MachineClientTestHost.OrdersRead,
            MachineClientTestHost.OrdersWrite,
            rolePermission);

        using var response = await caller.PostAsJsonAsync(
            new Uri(MachineClientTestHost.AdminPath, UriKind.Relative),
            new CreateMachineClientRequest("Nightly sync", role),
            Ct);

        response.IsSuccessStatusCode.Should().BeFalse("the forbidden-role list is kept beside the ceiling");
        host.Store.Rows.Should().BeEmpty();
    }

    // -- A2: rotate --
    [Fact]
    public async Task Rotate_CallerLackingOneOfTheRolesPermissions_IsRefusedWithTheCeilingCode_AndTheSecretIsUnchanged()
    {
        await using var host = await MachineClientTestHost.StartAsync();
        var created = await CreateAsOperatorAsync(host);
        var caller = ClerkClient(host, AdministrationPermissions.ManageClients, MachineClientTestHost.OrdersRead);

        using var response = await caller.PostAsync(RotateUri(created.Client.ClientId), null, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync(Ct);
        body.Should().Contain(CeilingCode);
        body.Should().NotContain(MachineClientTestHost.OrdersWrite, "the refusal names no permission");
        host.Store.Rows.Single().SecondarySecretHash.Should().BeNull("no new secret is minted");
    }

    [Fact]
    public async Task Rotate_CallerHoldingEveryPermissionOfTheRole_Succeeds()
    {
        await using var host = await MachineClientTestHost.StartAsync();
        var created = await CreateAsOperatorAsync(host);
        var caller = ClerkClient(
            host,
            AdministrationPermissions.ManageClients,
            MachineClientTestHost.OrdersRead,
            MachineClientTestHost.OrdersWrite);

        using var response = await caller.PostAsync(RotateUri(created.Client.ClientId), null, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        host.Store.Rows.Single().SecondarySecretHash.Should().NotBeNull();
    }

    [Fact]
    public async Task Rotate_AfterTheServiceAccountWasMovedToARoleTheCallerLacks_IsRefused()
    {
        await using var host = await MachineClientTestHost.StartAsync();
        var created = await CreateAsOperatorAsync(host);
        host.Accounts.ChangeRole(created.Client.ServiceAccountUserId, MachineClientTestHost.UserAdminRole);

        using var response = await host.OperatorClient().PostAsync(RotateUri(created.Client.ClientId), null, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the ceiling reads the account's role now, not at creation");
        host.Store.Rows.Single().SecondarySecretHash.Should().BeNull();
    }

    // -- A4: admin_action counter --
    [Fact]
    public async Task Create_Completed_CountsOneAdminAction_TaggedMachineClientCreate()
    {
        await using var host = await MachineClientTestHost.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var sut = Controller(scope.ServiceProvider, Clerk(AdministrationPermissions.ManageClients, MachineClientTestHost.OrdersRead, MachineClientTestHost.OrdersWrite));
        using var recorder = new AdminActionRecorder();

        var result = await sut.CreateAsync(new CreateMachineClientRequest("Nightly sync", MachineClientTestHost.IntegrationRole), Ct);

        result.Result.Should().BeOfType<OkObjectResult>();
        recorder.Measurements.Should().ContainSingle().Which.Should().Be((1L, "machine_client_create"));
    }

    [Fact]
    public async Task Rotate_Completed_CountsOneAdminAction_TaggedMachineClientRotate()
    {
        await using var host = await MachineClientTestHost.StartAsync();
        var created = await CreateAsOperatorAsync(host);
        await using var scope = host.Services.CreateAsyncScope();
        var sut = Controller(scope.ServiceProvider, Clerk(AdministrationPermissions.ManageClients, MachineClientTestHost.OrdersRead, MachineClientTestHost.OrdersWrite));
        using var recorder = new AdminActionRecorder();

        var result = await sut.RotateAsync(created.Client.ClientId, Ct);

        result.Result.Should().BeOfType<OkObjectResult>();
        recorder.Measurements.Should().ContainSingle().Which.Should().Be((1L, "machine_client_rotate"));
    }

    [Fact]
    public async Task CreateAndRotate_Refused_CountNothing()
    {
        await using var host = await MachineClientTestHost.StartAsync();
        var created = await CreateAsOperatorAsync(host);
        await using var scope = host.Services.CreateAsyncScope();
        var sut = Controller(scope.ServiceProvider, Clerk(AdministrationPermissions.ManageClients, MachineClientTestHost.OrdersRead));
        using var recorder = new AdminActionRecorder();

        var create = await sut.CreateAsync(new CreateMachineClientRequest("Nightly sync", MachineClientTestHost.IntegrationRole), Ct);
        var rotate = await sut.RotateAsync(created.Client.ClientId, Ct);

        create.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        rotate.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        recorder.Measurements.Should().BeEmpty("only a completed action is counted");
    }

    // -- Helpers --
    private static Uri RotateUri(Guid clientId) =>
        new($"{MachineClientTestHost.AdminPath}/{clientId}/rotate", UriKind.Relative);

    private static HttpClient ClerkClient(MachineClientTestHost host, params string[] permissions)
    {
        var tokens = host.Services.GetRequiredService<ITokenService>();
        Claim[] claims = [.. permissions.Select(p => new Claim(AuthClaimTypes.Permission, p))];
        return host.BearerClient(tokens.GenerateAccessToken(901, "clerk@example.com", ClerkRole, "Clerk", claims));
    }

    private static ClaimsPrincipal Clerk(params string[] permissions) =>
        new(new ClaimsIdentity(
            [
                new Claim(AuthClaimTypes.Subject, "901"),
                new Claim(ClaimTypes.Role, ClerkRole),
                .. permissions.Select(p => new Claim(AuthClaimTypes.Permission, p)),
            ],
            "Bearer"));

    private static RoutedMachineClientsController Controller(IServiceProvider services, ClaimsPrincipal user) =>
        new()
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user, RequestServices = services },
            },
        };

    private static async Task<MachineClientSecretResponse> CreateAsOperatorAsync(MachineClientTestHost host)
    {
        using var response = await host.OperatorClient().PostAsJsonAsync(
            new Uri(MachineClientTestHost.AdminPath, UriKind.Relative),
            new CreateMachineClientRequest("Nightly sync", MachineClientTestHost.IntegrationRole),
            Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<MachineClientSecretResponse>(Ct))!;
    }

    /// <summary>
    /// Listens to <c>mmca.auth.admin_action</c> on the <c>MMCA.Common.Auth</c> meter, keeping only the
    /// measurements recorded in the async flow of the test that created it (the meter is process-wide).
    /// </summary>
    private sealed class AdminActionRecorder : IDisposable
    {
        private static readonly AsyncLocal<AdminActionRecorder?> Current = new();

        private readonly MeterListener _listener = new();
        private readonly List<(long Value, string? Action)> _measurements = [];
        private readonly Lock _gate = new();

        public AdminActionRecorder()
        {
            Current.Value = this;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "MMCA.Common.Auth" && instrument.Name == "mmca.auth.admin_action")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                if (!ReferenceEquals(Current.Value, this))
                {
                    return;
                }

                // A measurement carrying anything but the single action tag records a marker no assertion accepts.
                string? action = tags.Length == 1 ? null : "unexpected-tag-count";
                foreach (var tag in tags)
                {
                    if (tag.Key == "action" && tags.Length == 1)
                    {
                        action = tag.Value?.ToString();
                    }
                }

                lock (_gate)
                {
                    _measurements.Add((value, action));
                }
            });
            _listener.Start();
        }

        public IReadOnlyList<(long Value, string? Action)> Measurements
        {
            get
            {
                lock (_gate)
                {
                    return [.. _measurements];
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
