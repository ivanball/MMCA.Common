using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MMCA.Common.API.Controllers.Notifications;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Notifications.PushNotifications;
using Moq;

namespace MMCA.Common.API.Tests.Controllers.Notifications;

/// <summary>
/// Tests for <see cref="DevicesController"/> (ADR-044): the authenticated device-installation
/// endpoints stamp ownership server-side from the current user, pass through registrar
/// failures as Problem Details, and answer 204 on success (PUT upsert and idempotent DELETE).
/// </summary>
public sealed class DevicesControllerTests
{
    private readonly Mock<IPushDeviceRegistrar> _registrar = new();
    private readonly Mock<ICurrentUserService> _currentUserService = new();

    private static DeviceInstallationRequest CreateRequest() => new()
    {
        InstallationId = "3f0c2f9c1e8b4b6c9d3a5e7f0a1b2c3d",
        Platform = DeviceInstallationRequest.FcmV1Platform,
        PushChannel = "fcm-registration-token",
    };

    private DevicesController CreateController(UserIdentifierType? userId = 42)
    {
        _currentUserService.Setup(x => x.UserId).Returns(userId);
        return new(_registrar.Object, _currentUserService.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    [Fact]
    public async Task UpsertAsync_StampsOwnershipFromCurrentUser()
    {
        _registrar
            .Setup(x => x.UpsertAsync(42, It.IsAny<DeviceInstallationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        var controller = CreateController();

        var result = await controller.UpsertAsync(CreateRequest(), TestContext.Current.CancellationToken);

        result.Should().BeOfType<NoContentResult>();
        _registrar.Verify(
            x => x.UpsertAsync(42, It.Is<DeviceInstallationRequest>(r => r.PushChannel == "fcm-registration-token"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(nameof(DevicesController.UpsertAsync))]
    [InlineData(nameof(DevicesController.DeleteAsync))]
    public async Task DeviceAction_WithoutAuthenticatedUser_IsUnauthorized(string action)
    {
        var controller = CreateController(userId: null);

        IActionResult result = action switch
        {
            nameof(DevicesController.UpsertAsync) => await controller.UpsertAsync(CreateRequest(), TestContext.Current.CancellationToken),
            nameof(DevicesController.DeleteAsync) => await controller.DeleteAsync("abc123", TestContext.Current.CancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown action."),
        };

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        _registrar.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UpsertAsync_WhenRegistrarRejects_ReturnsProblemDetails()
    {
        _registrar
            .Setup(x => x.UpsertAsync(42, It.IsAny<DeviceInstallationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Validation("PushDevice.UnsupportedPlatform", "Bad platform.")));
        var controller = CreateController();

        var result = await controller.UpsertAsync(CreateRequest(), TestContext.Current.CancellationToken);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    // L176 review (R1): the MAUI client keys its mint-and-retry on this status.
    [Fact]
    public async Task UpsertAsync_WhenTheInstallationBelongsToAnotherDevice_Returns409()
    {
        _registrar
            .Setup(x => x.UpsertAsync(42, It.IsAny<DeviceInstallationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Conflict("PushDevice.InstallationConflict", "Taken.")));
        var controller = CreateController();

        var result = await controller.UpsertAsync(CreateRequest(), TestContext.Current.CancellationToken);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task DeleteAsync_ScopesTheDeleteToTheCurrentUser()
    {
        _registrar
            .Setup(x => x.DeleteAsync(42, "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        var controller = CreateController();

        var result = await controller.DeleteAsync("abc123", TestContext.Current.CancellationToken);

        result.Should().BeOfType<NoContentResult>();
        _registrar.Verify(
            x => x.DeleteAsync(42, "abc123", It.IsAny<CancellationToken>()),
            Times.Once,
            "the installation id comes from the client, so the owner must be stamped server-side");
    }

    [Fact]
    public async Task DeleteAsync_WhenInstallationIsUnknownOrNotOwned_StillReturnsNoContent()
    {
        // Both cases reach the controller as a successful registrar result on purpose: answering
        // 404 for one and 204 for the other would let a caller probe for other users' ids.
        _registrar
            .Setup(x => x.DeleteAsync(42, "someone-elses-id", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        var controller = CreateController();

        var result = await controller.DeleteAsync("someone-elses-id", TestContext.Current.CancellationToken);

        result.Should().BeOfType<NoContentResult>();
    }

    [Fact]
    public async Task DeleteAsync_WhenRegistrarFails_ReturnsProblemDetails()
    {
        _registrar
            .Setup(x => x.DeleteAsync(42, "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Validation("PushDevice.DeleteFailed", "Hub unavailable.")));
        var controller = CreateController();

        var result = await controller.DeleteAsync("abc123", TestContext.Current.CancellationToken);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    // CLD-101: one shape check on both entry points, before any vendor adapter builds an address
    // from the id (the DELETE route value never passes through the request record).
    [Theory]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a%2Fb")]
    [InlineData("a?b=c")]
    [InlineData("id with space")]
    [InlineData("")]
    public async Task DeviceAction_WithAnUnsafeInstallationId_IsRefusedBeforeTheRegistrar(string installationId)
    {
        var controller = CreateController();

        var upsert = await controller.UpsertAsync(CreateRequest() with { InstallationId = installationId }, TestContext.Current.CancellationToken);
        var delete = await controller.DeleteAsync(installationId, TestContext.Current.CancellationToken);

        foreach (var result in new[] { upsert, delete })
        {
            var problem = result.Should().BeOfType<ObjectResult>().Subject;
            problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        }

        _registrar.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DeviceAction_WithAnIdOverTheMaximumLength_IsRefused()
    {
        var controller = CreateController();

        var result = await controller.DeleteAsync(new string('a', DeviceInstallationId.MaxLength + 1), TestContext.Current.CancellationToken);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        _registrar.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("3f0c2f9c1e8b4b6c9d3a5e7f0a1b2c3d")]
    [InlineData("3F0C2F9C-1E8B-4B6C-9D3A-5E7F0A1B2C3D")]
    [InlineData("device_1")]
    public void DeviceInstallationId_AcceptsGuidsAndTheSafeCharset(string installationId) =>
        DeviceInstallationId.IsValid(installationId).Should().BeTrue();
}
