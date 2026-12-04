using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.Administration;
using MMCA.Common.Application.Auth.ViewAs;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.Auth.Responses;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Administration;

/// <summary>
/// Security fix 2026-12-03 item A4 at the user-administration controller: each completed role change,
/// lock, unlock and view-as start adds exactly one <c>mmca.auth.admin_action</c> measurement on the
/// <c>MMCA.Common.Auth</c> meter, tagged only with its <c>action</c> (never a user id, address or IP);
/// a refused action adds none.
/// </summary>
public sealed class UsersAdminActionMetricsTests
{
    private const UserIdentifierType TargetUserId = 4242;
    private const UserIdentifierType ActorUserId = 7171;
    private const string Admin = "Admin";

    private readonly Mock<IUserAdministrationService<TestUserDto>> _users = new();

    public UsersAdminActionMetricsTests()
    {
        _users
            .Setup(x => x.GetRoleAsync(TargetUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(Admin));
        _users
            .Setup(x => x.SetRolesAsync(It.IsAny<UserIdentifierType>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        _users
            .Setup(x => x.SetLockedAsync(It.IsAny<UserIdentifierType>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
    }

    [Theory]
    [InlineData("set-roles", "role_change")]
    [InlineData("lock", "lock")]
    [InlineData("unlock", "unlock")]
    public async Task ACompletedAction_CountsExactlyOnce_WithItsActionTag(string action, string expectedTag)
    {
        var sut = CreateController(ActorUserId);
        using var recorder = new AdminActionRecorder();

        ActionResult result = await InvokeAsync(sut, action);

        result.Should().BeOfType<NoContentResult>();
        var measurement = recorder.Measurements.Should().ContainSingle().Subject;
        measurement.Value.Should().Be(1);
        measurement.Tags.Should().ContainSingle("the counter carries only the action tag")
            .Which.Should().Be(new KeyValuePair<string, string?>("action", expectedTag));
    }

    [Theory]
    [InlineData("set-roles")]
    [InlineData("lock")]
    [InlineData("unlock")]
    public async Task ARefusedAction_CountsNothing(string action)
    {
        _users
            .Setup(x => x.SetRolesAsync(It.IsAny<UserIdentifierType>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Conflict("Test.Refused", "Refused.")));
        _users
            .Setup(x => x.SetLockedAsync(It.IsAny<UserIdentifierType>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Conflict("Test.Refused", "Refused.")));
        var sut = CreateController(ActorUserId);
        using var recorder = new AdminActionRecorder();

        ActionResult result = await InvokeAsync(sut, action);

        result.Should().NotBeOfType<NoContentResult>();
        recorder.Measurements.Should().BeEmpty("only a completed action is counted");
    }

    [Fact]
    public async Task ASelfTargetedAction_IsRefused_AndCountsNothing()
    {
        var sut = CreateController(TargetUserId);
        using var recorder = new AdminActionRecorder();

        await sut.LockAsync(TargetUserId);

        recorder.Measurements.Should().BeEmpty();
    }

    [Fact]
    public async Task ACompletedViewAsStart_CountsExactlyOnce_WithTheViewAsStartTag()
    {
        var viewAs = new Mock<IViewAsService>();
        viewAs
            .Setup(v => v.StartAsync(ActorUserId, TargetUserId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success(new ViewAsGrantResponse("view-as-token", DateTime.UtcNow.AddMinutes(15), Guid.NewGuid(), TargetUserId)));
        var sut = CreateController(ActorUserId);
        using var recorder = new AdminActionRecorder();

        var result = await sut.StartViewAsAsync(TargetUserId, new StartViewAsRequest("Ticket 4411"), ViewAsOn(), viewAs.Object);

        result.Result.Should().BeOfType<OkObjectResult>();
        var measurement = recorder.Measurements.Should().ContainSingle().Subject;
        measurement.Value.Should().Be(1);
        measurement.Tags.Should().ContainSingle()
            .Which.Should().Be(new KeyValuePair<string, string?>("action", "view_as_start"));
    }

    [Fact]
    public async Task ARefusedViewAsStart_CountsNothing()
    {
        var viewAs = new Mock<IViewAsService>();
        viewAs
            .Setup(v => v.StartAsync(ActorUserId, TargetUserId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure<ViewAsGrantResponse>(Error.Forbidden("ViewAs.TargetIsStaff", "No.")));
        var sut = CreateController(ActorUserId);
        using var recorder = new AdminActionRecorder();

        await sut.StartViewAsAsync(TargetUserId, new StartViewAsRequest("Ticket 4411"), ViewAsOn(), viewAs.Object);

        recorder.Measurements.Should().BeEmpty();
    }

    [Theory]
    [InlineData("set-roles")]
    [InlineData("lock")]
    [InlineData("unlock")]
    public async Task NoTagEverCarriesAUserId(string action)
    {
        var sut = CreateController(ActorUserId);
        using var recorder = new AdminActionRecorder();

        await InvokeAsync(sut, action);

        foreach (var tag in recorder.Measurements.SelectMany(m => m.Tags))
        {
            (tag.Value ?? string.Empty).Should().NotContain(TargetUserId.ToString(CultureInfo.InvariantCulture));
            (tag.Value ?? string.Empty).Should().NotContain(ActorUserId.ToString(CultureInfo.InvariantCulture));
        }
    }

    // -- Helpers --
    private static IOptions<ViewAsSettings> ViewAsOn() => Options.Create(new ViewAsSettings { Enabled = true });

    private static Task<ActionResult> InvokeAsync(TestUsersAdminController sut, string action) =>
        action switch
        {
            "set-roles" => sut.SetRolesAsync(TargetUserId, new SetUserRolesRequest([Admin])),
            "lock" => sut.LockAsync(TargetUserId),
            "unlock" => sut.UnlockAsync(TargetUserId),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
        };

    private TestUsersAdminController CreateController(UserIdentifierType callerId)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IPermissionRegistry>(new PermissionRegistry(new Dictionary<string, IReadOnlySet<string>>
        {
            [Admin] = new HashSet<string>(StringComparer.Ordinal) { AdministrationPermissions.ManageUsers, AdministrationPermissions.ManageRoles },
        }));

        var caller = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(AuthClaimTypes.Subject, callerId.ToString(CultureInfo.InvariantCulture)), new Claim(ClaimTypes.Role, Admin)],
            "Bearer"));

        return new TestUsersAdminController(_users.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = caller, RequestServices = services.BuildServiceProvider() },
            },
        };
    }

    /// <summary>
    /// Listens to <c>mmca.auth.admin_action</c> on the <c>MMCA.Common.Auth</c> meter, keeping only the
    /// measurements recorded in the async flow of the test that created it (the meter is process-wide).
    /// </summary>
    private sealed class AdminActionRecorder : IDisposable
    {
        private static readonly AsyncLocal<AdminActionRecorder?> Current = new();

        private readonly MeterListener _listener = new();
        private readonly List<(long Value, List<KeyValuePair<string, string?>> Tags)> _measurements = [];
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

                var copied = new List<KeyValuePair<string, string?>>();
                foreach (var tag in tags)
                {
                    copied.Add(new KeyValuePair<string, string?>(tag.Key, tag.Value?.ToString()));
                }

                lock (_gate)
                {
                    _measurements.Add((value, copied));
                }
            });
            _listener.Start();
        }

        public IReadOnlyList<(long Value, List<KeyValuePair<string, string?>> Tags)> Measurements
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
