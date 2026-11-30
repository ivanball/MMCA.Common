using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Interfaces.Infrastructure.Notifications;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Notifications.PushNotifications;

namespace MMCA.Common.Azure.Notifications;

/// <summary>
/// Azure Notification Hubs implementation of <see cref="IPushDeviceRegistrar"/> (ADR-044).
/// Uses the installation model (client-owned stable ids, full upsert semantics) and stamps
/// every installation with its owner's <c>user:{id}</c> tag so sends can target users. Talks to the
/// hub through <see cref="INotificationHubRestClient"/>; resolved only through
/// <c>AddAzureNotificationHubsPush</c>.
/// </summary>
internal sealed class AzureNotificationHubDeviceRegistrar(
    INotificationHubRestClient hubClient,
    ILogger<AzureNotificationHubDeviceRegistrar> logger) : IPushDeviceRegistrar
{
    /// <summary>The system tag prefix the hub stamps on every registration an installation owns.</summary>
    private const string InstallationIdTagPrefix = "$InstallationId:{";

    /// <summary>Registrations read per page; the hub caps a page at 100.</summary>
    private const int RegistrationPageSize = 100;

    /// <inheritdoc />
    public async Task<Result> UpsertAsync(UserIdentifierType userId, DeviceInstallationRequest request, CancellationToken cancellationToken = default)
    {
        NotificationHubPlatform? platform = request.Platform.ToUpperInvariant() switch
        {
            "FCMV1" => NotificationHubPlatform.FcmV1,
            "APNS" => NotificationHubPlatform.Apns,
            _ => null,
        };
        if (platform is null)
        {
            return Result.Failure(Error.Validation(
                code: "PushDevice.UnsupportedPlatform",
                message: $"Platform must be '{DeviceInstallationRequest.FcmV1Platform}' or '{DeviceInstallationRequest.ApnsPlatform}'.",
                source: nameof(AzureNotificationHubDeviceRegistrar)));
        }

        var installation = new NotificationHubInstallation(
            request.InstallationId,
            platform.Value,
            request.PushChannel,
            [NativePushUserTags.UserTag(userId)]);

        try
        {
            // The id is client-supplied and the upsert is a full overwrite, so writing over another
            // user's installation would re-tag and re-point their device. The installation id is per
            // DEVICE, though, so a second user signing in on the same phone legitimately presents an
            // id the previous user owns: when the request also carries the installation's current
            // push channel, the caller holds the device and the installation is handed over (re-tagged
            // below, so the previous owner's pushes stop). Without the channel the answer is a
            // conflict rather than a silent success: ids are random client GUIDs, so "taken" reveals
            // nothing an attacker could use, and the client recovers by minting a fresh id.
            if (await ClaimedByAnotherDeviceAsync(request, userId, cancellationToken).ConfigureAwait(false))
            {
                return Result.Failure(Error.Conflict(
                    code: "PushDevice.InstallationConflict",
                    message: "The installation id is registered to another device. Generate a new installation id and retry.",
                    source: nameof(AzureNotificationHubDeviceRegistrar)));
            }

            await hubClient.CreateOrUpdateInstallationAsync(installation, cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }
        catch (NotificationHubException ex)
        {
            logger.LogError(ex, "Device installation upsert failed");
            return Result.Failure(Error.Unavailable(
                code: "PushDevice.UpsertFailed",
                message: "The device could not be registered for push notifications.",
                source: nameof(AzureNotificationHubDeviceRegistrar)));
        }
    }

    /// <inheritdoc />
    public async Task<Result> DeleteAsync(UserIdentifierType userId, string installationId, CancellationToken cancellationToken = default)
    {
        try
        {
            // The hub is the only ownership store: the installation's tags carry the
            // user:{id} stamp written by UpsertAsync, so read-then-delete is the check.
            // A concurrent re-registration of the same id between the two calls is the
            // owner's own doing, so no lock is warranted.
            var installation = await hubClient.GetInstallationAsync(installationId, cancellationToken).ConfigureAwait(false);
            if (!OwnedBy(installation, userId))
            {
                // Someone else's installation (or one registered before ownership tagging).
                // Reported as success: see the interface remarks on the existence oracle.
                return Result.Success();
            }

            await hubClient.DeleteInstallationAsync(installationId, cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }
        catch (NotificationHubException ex) when (ex.IsEntityNotFound)
        {
            // Idempotent delete: an unknown installation is already the desired state.
            return Result.Success();
        }
        catch (NotificationHubException ex)
        {
            logger.LogError(ex, "Device installation delete failed");
            return DeleteFailed();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The hub has no "installations by tag" query, but every installation is materialized as
    /// registrations that carry its tags plus the system tag <c>$InstallationId:{id}</c>. Listing the
    /// registrations under the owner's <c>user:{id}</c> tag, paged by continuation token, therefore
    /// yields the user's installation ids, and each one goes through <see cref="DeleteAsync"/>, which re-reads the
    /// installation and deletes it only while the owner tag is still on it.
    /// </remarks>
    public async Task<Result> DeleteAllForUserAsync(UserIdentifierType userId, CancellationToken cancellationToken = default)
    {
        HashSet<string> installationIds;
        try
        {
            installationIds = await FindInstallationIdsAsync(userId, cancellationToken).ConfigureAwait(false);
        }
        catch (NotificationHubException ex)
        {
            logger.LogError(ex, "Listing a user's device installations failed");
            return DeleteFailed();
        }

        foreach (var installationId in installationIds)
        {
            var deleted = await DeleteAsync(userId, installationId, cancellationToken).ConfigureAwait(false);
            if (deleted.IsFailure)
            {
                // The ones already deleted stay deleted, so a retry converges on the rest.
                return deleted;
            }
        }

        return Result.Success();
    }

    /// <summary>
    /// The installation ids behind every registration tagged with the user's owner tag, read from
    /// each registration's <c>$InstallationId:{id}</c> system tag. A registration without one (made
    /// through the registration model, which this registrar never uses) contributes nothing.
    /// </summary>
    private async Task<HashSet<string>> FindInstallationIdsAsync(UserIdentifierType userId, CancellationToken cancellationToken)
    {
        var ownerTag = NativePushUserTags.UserTag(userId);
        var installationIds = new HashSet<string>(StringComparer.Ordinal);
        var continuationToken = string.Empty;
        do
        {
            var page = await hubClient
                .GetRegistrationsByTagAsync(ownerTag, continuationToken, RegistrationPageSize, cancellationToken)
                .ConfigureAwait(false);
            foreach (var tag in page.RegistrationTags.SelectMany(tags => tags))
            {
                if (TryReadInstallationId(tag, out var installationId))
                {
                    installationIds.Add(installationId);
                }
            }

            continuationToken = page.ContinuationToken;
        }
        while (!string.IsNullOrEmpty(continuationToken));

        return installationIds;
    }

    /// <summary>Reads the id out of a <c>$InstallationId:{id}</c> system tag (case-insensitive, as the hub matches it).</summary>
    private static bool TryReadInstallationId(string? tag, out string installationId)
    {
        installationId = string.Empty;
        if (tag is null
            || tag.Length <= InstallationIdTagPrefix.Length + 1
            || !tag.StartsWith(InstallationIdTagPrefix, StringComparison.OrdinalIgnoreCase)
            || tag[^1] != '}')
        {
            return false;
        }

        installationId = tag[InstallationIdTagPrefix.Length..^1];
        return true;
    }

    /// <summary>
    /// Whether the installation already exists, carries a different user's owner tag, AND points at a
    /// different push channel than the request. An unknown id, an installation registered before
    /// ownership tagging, or one whose channel the caller presents (the same physical device changing
    /// hands) is free for the caller to claim.
    /// </summary>
    private async Task<bool> ClaimedByAnotherDeviceAsync(DeviceInstallationRequest request, UserIdentifierType userId, CancellationToken cancellationToken)
    {
        NotificationHubInstallationState? existing;
        try
        {
            existing = await hubClient.GetInstallationAsync(request.InstallationId, cancellationToken).ConfigureAwait(false);
        }
        catch (NotificationHubException ex) when (ex.IsEntityNotFound)
        {
            return false;
        }

        var ownTag = NativePushUserTags.UserTag(userId);
        var ownedByAnotherUser = existing is { Tags: { } tags }
            && tags.Any(tag => tag.StartsWith(NativePushUserTags.UserTagPrefix, StringComparison.Ordinal)
                && !string.Equals(tag, ownTag, StringComparison.Ordinal));
        return ownedByAnotherUser
            && !string.Equals(existing!.PushChannel, request.PushChannel, StringComparison.Ordinal);
    }

    private static bool OwnedBy(NotificationHubInstallationState? installation, UserIdentifierType userId) =>
        installation?.Tags is { } tags && tags.Contains(NativePushUserTags.UserTag(userId), StringComparer.Ordinal);

    private static Result DeleteFailed() =>
        Result.Failure(Error.Unavailable(
            code: "PushDevice.DeleteFailed",
            message: "The device could not be unregistered from push notifications.",
            source: nameof(AzureNotificationHubDeviceRegistrar)));
}
