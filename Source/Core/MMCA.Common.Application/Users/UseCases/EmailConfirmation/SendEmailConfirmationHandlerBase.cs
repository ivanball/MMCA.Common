using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth.EmailConfirmation;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.Users.Emails;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Users.UseCases.EmailConfirmation;

/// <summary>
/// The shared send-a-confirmation-link workflow: resolve the account behind the address, mint a
/// single-use token, and email it. An inline dispatch only schedules the command as an internal
/// command (ADR-114) and answers <see cref="Result.Success()"/>; the scheduled execution does the work,
/// whether the inline dispatch or the app's registration flow scheduled it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Anti-enumeration is the whole point of the success-always rule</b>, exactly as in
/// <c>ForgotPasswordHandlerBase</c>: the inline dispatch never looks the address up. It writes one
/// queue row and answers success, so neither the response nor its timing depends on whether the
/// address holds an account. Only the request validator can produce a 400, and it only inspects the
/// shape of the address; a failure to write the queue row does not depend on the address and is
/// returned.
/// </para>
/// <para>
/// <b>The scheduled execution</b> (<see cref="InternalCommandExecution.IsActive"/>) has no anonymous
/// caller to leak to, and acknowledging a transient fault would lose the mail the queue exists to
/// guarantee. A failed send propagates, and a throttle refusal returns its failure, so the row is
/// retried with backoff (and dead-lettered, visibly, if it never clears) instead of being acked:
/// earlier attempts that failed to send count against the per-address window, which is why a
/// registration's row must not drop the mail on a refusal. The permanent outcomes (malformed address,
/// no account, already confirmed) succeed, which keeps the at-least-once execution idempotent. A retry
/// issues a fresh token, replacing the undelivered one; the token is never issued inline, so a queue
/// row never carries the raw credential.
/// </para>
/// <para>
/// The email sender is the framework's existing <see cref="IEmailSender"/>; no new abstraction ships
/// with this workflow.
/// </para>
/// </remarks>
/// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
/// <typeparam name="TCommand">
/// The app's send-confirmation command record. It is also an <see cref="IInternalCommand"/>, because
/// the inline dispatch schedules it; give it an <see cref="InternalCommandNameAttribute"/>.
/// </typeparam>
/// <param name="unitOfWork">The unit of work the lookup override reaches a read repository through.</param>
/// <param name="tokenService">Issues the single-use confirmation token.</param>
/// <param name="emailSender">Sends the confirmation email.</param>
/// <param name="scheduler">Schedules the command from the inline dispatch.</param>
/// <param name="settings">The bound email-confirmation settings.</param>
/// <param name="logger">Logger for the confirmation audit lines.</param>
public abstract partial class SendEmailConfirmationHandlerBase<TUser, TCommand>(
    IUnitOfWork unitOfWork,
    IEmailConfirmationTokenService tokenService,
    IEmailSender emailSender,
    IInternalCommandScheduler scheduler,
    IOptions<EmailConfirmationSettings> settings,
    ILogger logger) : ICommandHandler<TCommand, Result>
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>
    where TCommand : ICommandWithRequest<SendEmailConfirmationRequest>, IInternalCommand
{
    /// <summary>The unit of work (exposed so the lookup override can reach a read repository).</summary>
    protected IUnitOfWork UnitOfWork => unitOfWork;

    /// <summary>The bound email-confirmation settings.</summary>
    protected EmailConfirmationSettings Settings => settings.Value;

    /// <inheritdoc />
    public async Task<Result> HandleAsync(TCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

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
            EmailConfirmationScheduleFailed(logger);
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
            EmailConfirmationRejected(logger, "malformed address");
            return Result.Success();
        }

        var user = await FindUntrackedByEmailAsync(email, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            EmailConfirmationRejected(logger, "no account for the address");
            return Result.Success();
        }

        // Already confirmed is a no-op, not a re-send: a live token for a confirmed address is of no
        // use to the owner and is one more redeemable secret in flight.
        if (IsAlreadyConfirmed(user))
        {
            EmailConfirmationRejected(logger, "address already confirmed");
            return Result.Success();
        }

        var tokenResult = await tokenService.IssueAsync(email.Value, user.Id, cancellationToken).ConfigureAwait(false);
        if (!tokenResult.TryGetValue(out var token))
        {
            // A throttle refusal is not an answer to a caller but a send that has not happened yet:
            // earlier attempts that failed to send still count against the per-address window, so
            // acking here would drop the mail. Fail, and let the backoff wait.
            EmailConfirmationDeferred(logger, user.Id);
            return Result.Failure(tokenResult.Errors);
        }

        // A send failure propagates: there is no caller to leak it to on this path, and the processor
        // logs it with the stack and retries the row.
        var (subject, body) = UserEmailResources.InRecipientCulture(
            user,
            () => (ComposeSubject(), ComposeBody(ComposeConfirmationLink(email.Value, token), token)));
        await emailSender.SendAsync(email.Value, subject, body, isHtml: true, cancellationToken).ConfigureAwait(false);

        EmailConfirmationRequested(logger, user.Id);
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
    /// Whether the account's address is already confirmed. The default reads
    /// <c>IEmailConfirmableUser</c> when the aggregate implements it, and otherwise answers false, so
    /// an app that has not adopted the contract still gets a working send workflow.
    /// </summary>
    /// <param name="user">The resolved account.</param>
    /// <returns><see langword="true"/> when no confirmation is needed.</returns>
    protected virtual bool IsAlreadyConfirmed(TUser user) =>
        user is Domain.Auth.IEmailConfirmableUser { IsEmailConfirmed: true };

    /// <summary>
    /// The subject line of the confirmation email, in the recipient's culture: both compose members run
    /// with the current UI culture set to the account's stored preference (the request's culture when
    /// it has none). Override to rebrand.
    /// </summary>
    /// <returns>The subject line.</returns>
    protected virtual string ComposeSubject() => UserEmailResources.Get("EmailConfirmation.Subject");

    /// <summary>
    /// The body of the confirmation email, in the recipient's culture. The default carries the link
    /// when one can be composed AND the raw token, because clients without deep linking (the MAUI head)
    /// need the token typed into the confirmation page by hand.
    /// </summary>
    /// <param name="confirmationLink">The prefilled URL, or <see langword="null"/> when none is configured.</param>
    /// <param name="token">The raw single-use token.</param>
    /// <returns>The HTML body to send.</returns>
    protected virtual string ComposeBody(string? confirmationLink, string token)
    {
        string minutes = Settings.TokenLifetimeMinutes.ToString(CultureInfo.InvariantCulture);
        string linkBlock = confirmationLink is null
            ? string.Empty
            : $"<p><a href=\"{WebUtility.HtmlEncode(confirmationLink)}\">{UserEmailResources.Get("EmailConfirmation.LinkText")}</a></p>";

        return $"<p>{UserEmailResources.Get("EmailConfirmation.Intro")}</p>"
            + linkBlock
            + $"<p>{UserEmailResources.Plural("EmailConfirmation.Code", Settings.TokenLifetimeMinutes, $"<strong>{WebUtility.HtmlEncode(token)}</strong>", minutes)}</p>"
            + $"<p>{UserEmailResources.Get("EmailConfirmation.Ignore")}</p>";
    }

    /// <summary>
    /// Builds the prefilled confirmation URL, or returns <see langword="null"/> when
    /// <see cref="EmailConfirmationSettings.ConfirmationUrl"/> is unconfigured (the email then degrades
    /// to the token alone rather than shipping a broken link).
    /// </summary>
    /// <param name="email">The normalized address the token was issued for.</param>
    /// <param name="token">The raw single-use token.</param>
    /// <returns>The confirmation URL, or <see langword="null"/>.</returns>
    /// <remarks>
    /// SECURITY: the address and the single-use token ride in the URL FRAGMENT, not the query string,
    /// for the reason documented on <c>ForgotPasswordHandlerBase.ComposeResetLink</c>: a fragment is
    /// never sent to a server, so the live token stays out of ingress access logs, out of request
    /// telemetry, and out of any <c>Referer</c> the page emits.
    /// </remarks>
    protected virtual string? ComposeConfirmationLink(string email, string token) =>
        string.IsNullOrWhiteSpace(Settings.ConfirmationUrl)
            ? null
            : $"{Settings.ConfirmationUrl}#email={Uri.EscapeDataString(email)}&token={Uri.EscapeDataString(token)}";

    [LoggerMessage(Level = LogLevel.Information, Message = "Email confirmation requested for user {UserId}; confirmation email sent")]
    private static partial void EmailConfirmationRequested(ILogger logger, UserIdentifierType userId);

    [LoggerMessage(Level = LogLevel.Error, Message = "An email confirmation request could not be scheduled; no confirmation email will be sent for it")]
    private static partial void EmailConfirmationScheduleFailed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled email confirmation for user {UserId} was throttled; the internal command will retry")]
    private static partial void EmailConfirmationDeferred(ILogger logger, UserIdentifierType userId);

    // No address and no account id, for the reason the password-reset rejection carries neither: the
    // confirmation endpoints answer identically whether or not the address exists.
    [LoggerMessage(Level = LogLevel.Information, Message = "Email confirmation request not actioned ({Reason})")]
    private static partial void EmailConfirmationRejected(ILogger logger, string reason);
}
