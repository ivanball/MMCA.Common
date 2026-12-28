using System.Globalization;
using System.Security.Claims;
using Microsoft.Extensions.Logging;
using MMCA.Common.Application.Auth.TwoFactor;
using MMCA.Common.Application.Interfaces;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.Users.Emails;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Responses;

namespace MMCA.Common.Application.Auth.Administration;

/// <summary>
/// The shared <see cref="ITwoFactorRemovalService"/> workflow over the app's own <typeparamref name="TUser"/>
/// aggregate. The app supplies only which role an account holds.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it is guarded this much.</b> Talking a help desk into removing a second factor is the known way
/// around one. So the staff member writes down how they checked the person, cannot do it for their own
/// account or for one with more permissions than theirs, and the person hears of it at the address on file.
/// </para>
/// <para>
/// <b>No removal without its record.</b> The record on the audit trail, the removal and the end of every
/// session are one transaction. A host whose audit trail is off has nowhere to keep the record, and the
/// removal is then refused (<see cref="RemovalNotRecordedCode"/>).
/// </para>
/// <para>
/// <b>What stays open.</b> An access token already issued works until it expires, minutes later. It is not
/// refused at once the way a lock refuses it, because the marker a lock writes would also keep the person from
/// signing in again.
/// </para>
/// </remarks>
/// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
/// <param name="unitOfWork">Reads the account, and holds the transaction.</param>
/// <param name="twoFactorStore">The account's second factor.</param>
/// <param name="sessions">Ends every session of the account.</param>
/// <param name="auditTrail">Keeps who removed it and how the person's identity was checked.</param>
/// <param name="rules">What the actor may do to the account. <c>AddApplication</c> registers it.</param>
/// <param name="emailSender">Tells the person.</param>
/// <param name="logger">Receives one line per removal, and a warning when the person could not be told.</param>
public abstract partial class TwoFactorRemovalServiceBase<TUser>(
    IUnitOfWork unitOfWork,
    ITwoFactorStore twoFactorStore,
    IUserSessionsAdministrationService sessions,
    IAuditTrailWriter auditTrail,
    UserAdministrationRules rules,
    IEmailSender emailSender,
    ILogger logger) : ITwoFactorRemovalService
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>, IEmailIdentifiedUser
{
    /// <summary>The least that says how somebody was identified, in characters after trimming.</summary>
    public const int IdentityCheckMinLength = 10;

    /// <summary>The most that is kept, in characters after trimming.</summary>
    public const int IdentityCheckMaxLength = 500;

    /// <summary>Code returned when the identity check is missing, too short or too long.</summary>
    public const string IdentityCheckInvalidCode = "UserAdministration.IdentityCheckInvalid";

    /// <summary>Code returned when the host keeps no audit trail, so the removal could not be recorded.</summary>
    public const string RemovalNotRecordedCode = "UserAdministration.RemovalNotRecorded";

    /// <summary>The operation the removal is recorded under on the account's audit trail.</summary>
    public const string AuditOperation = "TwoFactorRemoved";

    private const string AuditNoteName = "IdentityCheck";

    /// <inheritdoc />
    public async Task<Result<TwoFactorRemovalResponse>> RemoveAsync(
        ClaimsPrincipal actor,
        UserIdentifierType userId,
        string? identityCheck,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);

        var ownAccount = UserAdministrationRules.CheckNotOwnAccount(actor, userId);
        if (ownAccount.IsFailure)
        {
            return Result.Failure<TwoFactorRemovalResponse>(ownAccount.Errors);
        }

        var check = identityCheck?.Trim();
        if (check is not { Length: >= IdentityCheckMinLength and <= IdentityCheckMaxLength })
        {
            return Result.Failure<TwoFactorRemovalResponse>(IdentityCheckInvalid());
        }

        var user = await unitOfWork
            .GetReadRepository<TUser, UserIdentifierType>()
            .GetByIdAsync(userId, cancellationToken)
            .ConfigureAwait(false);
        if (user is null)
        {
            return Result.Failure<TwoFactorRemovalResponse>(Error.NotFound.WithSource(nameof(RemoveAsync)).WithTarget(typeof(TUser).Name));
        }

        var ceiling = rules.CheckPrivilegeCeiling(actor, GetRole(user));
        if (ceiling.IsFailure)
        {
            return Result.Failure<TwoFactorRemovalResponse>(ceiling.Errors);
        }

        var state = await twoFactorStore.GetAsync(userId, cancellationToken).ConfigureAwait(false);
        if (state?.IsTwoFactorEnabled != true)
        {
            return Result.Failure<TwoFactorRemovalResponse>(TwoFactorErrors.TwoFactorNotEnrolled(nameof(RemoveAsync)));
        }

        var actorId = actor.GetUserId();
        var removed = await unitOfWork
            .ExecuteInTransactionAsync(token => RecordAndRemoveAsync(actorId, userId, check, token), cancellationToken)
            .ConfigureAwait(false);
        if (removed.IsFailure)
        {
            return Result.Failure<TwoFactorRemovalResponse>(removed.Errors);
        }

        LogRemoved(logger, userId, actorId);
        return Result.Success(new TwoFactorRemovalResponse(await NotifyAsync(user, actorId).ConfigureAwait(false)));
    }

    /// <summary>The role the account holds, which decides who may administer it.</summary>
    /// <param name="user">The account.</param>
    /// <returns>The stored role.</returns>
    protected abstract string GetRole(TUser user);

    /// <summary>
    /// The subject line of the email to the person, with the current UI culture set to their language.
    /// Override to rebrand.
    /// </summary>
    /// <returns>The subject line.</returns>
    protected virtual string ComposeSubject() => UserEmailResources.Get("TwoFactorRemoved.Subject");

    /// <summary>
    /// The HTML body of the email to the person, in their language: what happened, what to do next, and what
    /// to do when it was not them. Override to rebrand, or to name whom to contact.
    /// </summary>
    /// <returns>The HTML body.</returns>
    protected virtual string ComposeBody() =>
        $"<p>{UserEmailResources.Get("TwoFactorRemoved.Intro")}</p>"
        + $"<p>{UserEmailResources.Get("TwoFactorRemoved.Next")}</p>"
        + $"<p>{UserEmailResources.Get("TwoFactorRemoved.NotYou")}</p>";

    private static Error IdentityCheckInvalid() =>
        Error.Validation(
            IdentityCheckInvalidCode,
            "Describe how the person's identity was checked, in 10 to 500 characters.",
            nameof(RemoveAsync),
            "identityCheck");

    private static Error RemovalNotRecorded() =>
        Error.Unexpected(
            RemovalNotRecordedCode,
            "The second factor was not removed, because this system keeps no audit trail to record the removal on.",
            nameof(RemoveAsync));

    private async Task<Result> RecordAndRemoveAsync(
        UserIdentifierType? actorId,
        UserIdentifierType userId,
        string identityCheck,
        CancellationToken cancellationToken)
    {
        var recorded = await auditTrail.RecordWithNoteAsync(
            typeof(TUser).FullName!,
            string.Create(CultureInfo.InvariantCulture, $"{userId}"),
            AuditOperation,
            actorId,
            AuditNoteName,
            identityCheck,
            cancellationToken).ConfigureAwait(false);
        if (!recorded)
        {
            return Result.Failure(RemovalNotRecorded());
        }

        var disabled = await twoFactorStore.DisableAsync(userId, cancellationToken).ConfigureAwait(false);
        if (disabled.IsFailure)
        {
            return disabled;
        }

        await sessions.SignOutEverywhereAsync(userId, cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    private async Task<bool> NotifyAsync(TUser user, UserIdentifierType? actorId)
    {
        try
        {
            var (subject, body) = UserEmailResources.InRecipientCulture(user, () => (ComposeSubject(), ComposeBody()));

            // Not the caller's token: the factor is gone, so the person is told even when the staff member has
            // closed the page meanwhile.
            await emailSender.SendAsync(user.Email.Value, subject, body, isHtml: true, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
#pragma warning disable CA1031 // Whatever the mail server answers, the removal has happened and must not be reported as failed.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // The type only: a mail server repeats the address in its refusal.
            LogNotNotified(logger, user.Id, actorId, exception.GetType());
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The second factor of user {UserId} was removed by administrator {ActorUserId}")]
    private static partial void LogRemoved(ILogger logger, UserIdentifierType userId, UserIdentifierType? actorUserId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The second factor of user {UserId} was removed by administrator {ActorUserId}, but the email that tells them could not be sent ({Failure})")]
    private static partial void LogNotNotified(ILogger logger, UserIdentifierType userId, UserIdentifierType? actorUserId, Type failure);
}
