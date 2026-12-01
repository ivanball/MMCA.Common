using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.SignInLinks;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.Users.Emails;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Users.UseCases.SignInLinks;

/// <summary>
/// The shared email-me-a-sign-in-link workflow (ADR-116): resolve the account behind the address,
/// mint a short-lived single-use token, and email the link. An inline dispatch only schedules the
/// command as an internal command (ADR-114) and answers <see cref="Result.Success()"/>; the scheduled
/// execution does the work.
/// </summary>
/// <remarks>
/// <para>
/// <b>Anti-enumeration is the whole point of the success-always rule</b>, exactly as in
/// <c>ForgotPasswordHandlerBase</c>: the inline dispatch never looks the address up. With the feature
/// enabled it writes one queue row and answers success (a failure to write the row, which does not
/// depend on the address, is returned); with it disabled it answers success and schedules nothing.
/// </para>
/// <para>
/// <b>The scheduled execution</b> (<see cref="InternalCommandExecution.IsActive"/>) resolves the
/// account and sends. A disabled feature, a malformed address, an address with no account and a
/// throttled request complete the row without an email (every row comes from an anonymous request,
/// so a throttle refusal is the limit doing its job); a failed send propagates, so the row is retried
/// with backoff and dead-lettered, visibly, if it never clears. The token is issued on this path
/// because nothing needs it before the response, and a queue row must not carry the raw credential.
/// </para>
/// <para>
/// This path never creates an account: an address with none gets no email. Creating the account is
/// what an invitation does, and an invitation is issued by the app with
/// <see cref="SignInLinkPurpose.Invite"/> through <see cref="ISignInLinkTokenService"/> directly. An app
/// that wants a request for such an address to re-issue a pending invitation overrides
/// <see cref="OnNoAccountAsync"/>; the handler's answer stays the same either way.
/// </para>
/// </remarks>
/// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
/// <typeparam name="TCommand">
/// The app's send-sign-in-link command record. It is also an <see cref="IInternalCommand"/>, because
/// the inline dispatch schedules it; give it an <see cref="InternalCommandNameAttribute"/>.
/// </typeparam>
/// <param name="unitOfWork">The unit of work the lookup override reaches a read repository through.</param>
/// <param name="tokenService">Issues the single-use sign-in token.</param>
/// <param name="emailSender">Sends the sign-in email.</param>
/// <param name="scheduler">Schedules the command from the inline dispatch.</param>
/// <param name="settings">The bound sign-in-link settings.</param>
/// <param name="logger">Logger for the sign-in-link audit lines.</param>
public abstract partial class SendSignInLinkHandlerBase<TUser, TCommand>(
    IUnitOfWork unitOfWork,
    ISignInLinkTokenService tokenService,
    IEmailSender emailSender,
    IInternalCommandScheduler scheduler,
    IOptions<SignInLinkSettings> settings,
    ILogger logger) : ICommandHandler<TCommand, Result>
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>
    where TCommand : ICommandWithRequest<SendSignInLinkRequest>, IInternalCommand
{
    /// <summary>The unit of work (exposed so the lookup override can reach a read repository).</summary>
    protected IUnitOfWork UnitOfWork => unitOfWork;

    /// <summary>The bound sign-in-link settings.</summary>
    protected SignInLinkSettings Settings => settings.Value;

    /// <inheritdoc />
    public async Task<Result> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!Settings.Enabled || string.IsNullOrWhiteSpace(Settings.SignInUrl))
        {
            SignInLinkRejected(logger, "sign-in links not enabled");
            return Result.Success();
        }

        return InternalCommandExecution.IsActive
            ? await SendAsync(command, cancellationToken).ConfigureAwait(false)
            : await ScheduleAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The inline dispatch: one queue row, the same answer for every address.</summary>
    private async Task<Result> ScheduleAsync(TCommand command, CancellationToken cancellationToken)
    {
        var scheduled = await scheduler.ScheduleAsync(command, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (scheduled.IsFailure)
        {
            SignInLinkScheduleFailed(logger);
            return Result.Failure(scheduled.Errors);
        }

        return Result.Success();
    }

    /// <summary>The scheduled execution: resolve, issue and send (see the class remarks).</summary>
    private async Task<Result> SendAsync(TCommand command, CancellationToken cancellationToken)
    {
        var emailResult = Email.Create(command.Request.Email);
        if (!emailResult.TryGetValue(out var email))
        {
            SignInLinkRejected(logger, "malformed address");
            return Result.Success();
        }

        var user = await FindUntrackedByEmailAsync(email, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            SignInLinkRejected(logger, "no account for the address");
            await NotifyNoAccountAsync(email, cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }

        var tokenResult = await tokenService
            .IssueAsync(email.Value, SignInLinkPurpose.SignIn, profile: null, cancellationToken)
            .ConfigureAwait(false);
        if (!tokenResult.TryGetValue(out var token))
        {
            SignInLinkRejected(logger, "request throttled");
            return Result.Success();
        }

        // Non-null: SignInUrl was checked above.
        string link = Settings.ComposeLink(email.Value, token)!;

        // A send failure propagates: there is no caller to leak it to on this path, and the processor
        // logs it with the stack and retries the row.
        var (subject, body) = UserEmailResources.InRecipientCulture(
            user,
            () => (ComposeSubject(), ComposeBody(link)));
        await emailSender.SendAsync(email.Value, subject, body, isHtml: true, cancellationToken).ConfigureAwait(false);

        SignInLinkRequested(logger, user.Id);
        return Result.Success();
    }

    /// <summary>
    /// Resolves the account behind <paramref name="email"/> without tracking it. Implement with the
    /// app's own no-tracking lookup; return <see langword="null"/> when no account matches.
    /// </summary>
    /// <param name="email">The normalized address from the request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The matching account, or <see langword="null"/>.</returns>
    protected abstract Task<TUser?> FindUntrackedByEmailAsync(Email email, CancellationToken cancellationToken);

    /// <summary>
    /// Called when the address holds no account, after the audit line and before the handler answers.
    /// Does nothing by default. An app whose invitations create the account on first redemption
    /// overrides it to re-issue the invitation for an address that holds one.
    /// </summary>
    /// <remarks>
    /// The handler's answer does not depend on the override: it still returns
    /// <see cref="Result.Success()"/>, and an exception the override throws (other than a
    /// cancellation) is logged and swallowed, so the response stays the same whether or not the
    /// address exists. Keep the override's own timing and side effects free of that signal too.
    /// </remarks>
    /// <param name="email">The normalized address from the request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the override's work is done.</returns>
    protected virtual Task OnNoAccountAsync(Email email, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// The subject line of the sign-in email, in the recipient's culture (both compose members run with
    /// the current UI culture set to the account's stored preference). Override to rebrand.
    /// </summary>
    /// <returns>The subject line.</returns>
    protected virtual string ComposeSubject() => UserEmailResources.Get("SignInLink.Subject");

    /// <summary>The HTML body of the sign-in email, in the recipient's culture. Override to rebrand.</summary>
    /// <param name="signInLink">The single-use link.</param>
    /// <returns>The HTML body to send.</returns>
    protected virtual string ComposeBody(string signInLink)
    {
        ArgumentNullException.ThrowIfNull(signInLink);

        string minutes = Settings.SignInLifetimeMinutes.ToString(CultureInfo.InvariantCulture);

        return $"<p>{UserEmailResources.Get("SignInLink.Intro")}</p>"
            + $"<p><a href=\"{WebUtility.HtmlEncode(signInLink)}\">{UserEmailResources.Get("SignInLink.LinkText")}</a></p>"
            + $"<p>{UserEmailResources.Plural("SignInLink.Expiry", Settings.SignInLifetimeMinutes, minutes)}</p>"
            + $"<p>{UserEmailResources.Get("SignInLink.Ignore")}</p>";
    }

    /// <summary>Runs <see cref="OnNoAccountAsync"/> so nothing it throws changes the handler's answer.</summary>
    private async Task NotifyNoAccountAsync(Email email, CancellationToken cancellationToken)
    {
        try
        {
            await OnNoAccountAsync(email, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SignInLinkNoAccountHookFailed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in link requested for user {UserId}; sign-in email sent")]
    private static partial void SignInLinkRequested(ILogger logger, UserIdentifierType userId);

    [LoggerMessage(Level = LogLevel.Error, Message = "A sign-in link request could not be scheduled; no sign-in email will be sent for it")]
    private static partial void SignInLinkScheduleFailed(ILogger logger);

    // No address and no account id: the endpoint answers identically whether or not the address exists.
    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in link request not actioned ({Reason})")]
    private static partial void SignInLinkRejected(ILogger logger, string reason);

    // No address: the override's failure must not identify the address that had no account.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in link no-account extension point failed; the request still answered success")]
    private static partial void SignInLinkNoAccountHookFailed(ILogger logger, Exception exception);
}
