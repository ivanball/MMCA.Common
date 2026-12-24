using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.FeatureManagement.Mvc;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Notifications;
using MMCA.Common.Shared.Notifications.PushNotifications;

namespace MMCA.Common.API.Controllers.Notifications;

/// <summary>
/// REST controller for native push device installations (ADR-044). Any authenticated user
/// manages THEIR device registrations: PUT upserts the installation (called after login and on
/// token rotation), DELETE removes it (called before logout). Installation ids are
/// client-generated GUIDs, so they are not enumerable; ownership is stamped server-side from
/// the authenticated user. Both actions refuse an id that fails <see cref="DeviceInstallationId.IsValid"/>
/// with 400 before any registrar call, because every vendor adapter builds an address from it.
/// A host serves this controller when it registered an <see cref="IPushDeviceRegistrar"/>, the inert
/// one <c>AddInfrastructure</c> registers included, so clients may call it unconditionally there.
/// </summary>
[ApiController]
[Route("Notifications/Devices")]
[ApiVersion("1.0")]
[FeatureGate(NotificationFeatures.PushNotifications)]
[Authorize]
public sealed class DevicesController(
    IPushDeviceRegistrar registrar,
    ICurrentUserService currentUserService) : ApiControllerBase
{
    /// <summary>
    /// Registers or refreshes this device's push installation (PUT /Notifications/Devices). Answers
    /// 409 when the installation id belongs to another user's device (the request does not carry
    /// that installation's push channel); the client then mints a new installation id and retries.
    /// </summary>
    [HttpPut]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status409Conflict, Type = typeof(ProblemDetails))]
    public async Task<ActionResult> UpsertAsync(
        [FromBody] DeviceInstallationRequest request,
        CancellationToken cancellationToken = default)
    {
        UserIdentifierType? userId = currentUserService.UserId;
        if (!userId.HasValue)
        {
            return HandleFailure([Error.Unauthorized("PushDevice.Unauthorized", "User is not authenticated.")]);
        }

        if (!DeviceInstallationId.IsValid(request.InstallationId))
        {
            return InvalidInstallationId();
        }

        Result result = await registrar.UpsertAsync(userId.Value, request, cancellationToken).ConfigureAwait(false);
        return result.IsFailure ? HandleFailure(result.Errors) : NoContent();
    }

    /// <summary>
    /// Removes a device installation (DELETE /Notifications/Devices/{installationId}). Idempotent,
    /// and scoped to the caller: the id comes from the client, so the registrar verifies the
    /// installation's owner tag before deleting. An id that does not exist and an id belonging to
    /// another user both answer 204 without deleting anything, so the response cannot be used to
    /// probe for other users' installation ids.
    /// </summary>
    [HttpDelete("{installationId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
    [ProducesResponseType(StatusCodes.Status401Unauthorized, Type = typeof(ProblemDetails))]
    public async Task<ActionResult> DeleteAsync(
        string installationId,
        CancellationToken cancellationToken = default)
    {
        UserIdentifierType? userId = currentUserService.UserId;
        if (!userId.HasValue)
        {
            return HandleFailure([Error.Unauthorized("PushDevice.Unauthorized", "User is not authenticated.")]);
        }

        if (!DeviceInstallationId.IsValid(installationId))
        {
            return InvalidInstallationId();
        }

        Result result = await registrar.DeleteAsync(userId.Value, installationId, cancellationToken).ConfigureAwait(false);
        return result.IsFailure ? HandleFailure(result.Errors) : NoContent();
    }

    private ObjectResult InvalidInstallationId() =>
        HandleFailure([Error.Validation(
            "PushDevice.InvalidInstallationId",
            "The installation id must be 1 to 128 letters, digits, '-' or '_'.",
            nameof(DevicesController))]);
}
