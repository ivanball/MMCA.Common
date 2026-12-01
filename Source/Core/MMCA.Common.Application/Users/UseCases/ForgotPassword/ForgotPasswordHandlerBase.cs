using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Mail;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.Users.Emails;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Users.UseCases.ForgotPassword;

/// <summary>
/// The shared start-a-password-reset workflow: resolve the account behind the address, mint a
/// single-use token, and email it. An inline dispatch only schedules the command as an internal
/// command (ADR-114) and answers <see cref="Result.Success()"/>; the scheduled execution does the work.
/// </summary>
/// <remarks>
/// <para>
/// <b>Anti-enumeration is the whole point of the success-always rule.</b> The inline dispatch (the
/// anonymous endpoint) never looks the address up: it writes one queue row and answers success, so
/// neither the response nor its timing depends on whether the address is registered. Only the request
/// validator can produce a 400, and it only inspects the shape of the address; a failure to write the
/// queue row is an infrastructure fault that does not depend on the address either, and it is returned.
/// </para>
/// <para>
/// <b>The scheduled execution</b> (<see cref="InternalCommandExecution.IsActive"/>) resolves the
/// account and sends. A malformed address, an address with no account and a throttled request
/// complete the row without an email: every row comes from an anonymous request, so a throttle refusal
/// is the per-address limit doing its job, not work to retry. A failed send propagates, so the row is
/// retried with backoff (a retry issues a fresh token, replacing the undelivered one) and dead-lettered,
/// visibly, if it never clears. The token is issued here rather than inline because nothing needs it
/// before the response, and carrying it in the queue row would store the raw credential the token
/// service keeps out of the database.
/// </para>
/// <para>
/// The command record stays app-side (<typeparamref name="TCommand"/>), matching
/// <c>ChangePasswordHandlerBase</c>: the base reads it only through <see cref="ICommandWithRequest{TRequest}"/>. Resolving an
/// account by email is the one app-specific step (each app's <c>User</c> stores the address
/// differently), so it is the single abstract member.
/// </para>
/// </remarks>
/// <typeparam name="TUser">The app's <c>User</c> aggregate.</typeparam>
/// <typeparam name="TCommand">
/// The app's forgot-password command record. It is also an <see cref="IInternalCommand"/>, because the
/// inline dispatch schedules it; give it an <see cref="InternalCommandNameAttribute"/>.
/// </typeparam>
/// <param name="unitOfWork">The unit of work the lookup override reaches a read repository through.</param>
/// <param name="tokenService">Issues the single-use reset token.</param>
/// <param name="emailSender">Sends the reset email.</param>
/// <param name="scheduler">Schedules the command from the inline dispatch.</param>
/// <param name="settings">The bound password-reset settings.</param>
/// <param name="logger">Logger for the password-reset audit lines.</param>
public abstract partial class ForgotPasswordHandlerBase<TUser, TCommand>(
    IUnitOfWork unitOfWork,
    IPasswordResetTokenService tokenService,
    IEmailSender emailSender,
    IInternalCommandScheduler scheduler,
    IOptions<PasswordResetSettings> settings,
    ILogger logger) : ICommandHandler<TCommand, Result>
    where TUser : AuditableAggregateRootEntity<UserIdentifierType>
    where TCommand : ICommandWithRequest<ForgotPasswordRequest>, IInternalCommand
{
    /// <summary>The unit of work (exposed so the lookup override can reach a read repository).</summary>
    protected IUnitOfWork UnitOfWork => unitOfWork;

    /// <summary>The bound password-reset settings.</summary>
    protected PasswordResetSettings Settings => settings.Value;

    /// <inheritdoc />
    public async Task<Result> HandleAsync(
        TCommand command,
        CancellationToken cancellationToken = default)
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
            PasswordResetScheduleFailed(logger);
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
            PasswordResetRejected(logger, "malformed address");
            return Result.Success();
        }

        var user = await FindUntrackedByEmailAsync(email, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            PasswordResetRejected(logger, "no account for the address");
            return Result.Success();
        }

        var tokenResult = await tokenService.IssueAsync(email.Value, user.Id, cancellationToken).ConfigureAwait(false);
        if (!tokenResult.TryGetValue(out var token))
        {
            PasswordResetRejected(logger, "request throttled");
            return Result.Success();
        }

        // A send failure propagates: there is no caller to leak it to on this path, and the processor
        // logs it with the stack and retries the row.
        var (subject, body) = UserEmailResources.InRecipientCulture(
            user,
            () => (ComposeSubject(), ComposeBody(ComposeResetLink(email.Value, token), token)));
        await emailSender.SendAsync(email.Value, subject, body, isHtml: true, cancellationToken).ConfigureAwait(false);

        PasswordResetRequested(logger, user.Id);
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
    /// The subject line of the reset email, in the recipient's culture: both compose members run with
    /// the current UI culture set to the account's stored preference (the request's culture when it
    /// has none). Override to rebrand.
    /// </summary>
    /// <returns>The subject line.</returns>
    protected virtual string ComposeSubject() => UserEmailResources.Get("ForgotPassword.Subject");

    /// <summary>
    /// The body of the reset email, in the recipient's culture. The default carries the reset link
    /// when one can be composed AND the raw token, because clients without deep linking (the MAUI head)
    /// need the token typed into the reset page by hand.
    /// </summary>
    /// <param name="resetLink">The prefilled reset URL, or <see langword="null"/> when no reset URL is configured.</param>
    /// <param name="token">The raw single-use token.</param>
    /// <returns>The HTML body to send.</returns>
    protected virtual string ComposeBody(string? resetLink, string token)
    {
        string minutes = Settings.TokenLifetimeMinutes.ToString(CultureInfo.InvariantCulture);
        string linkBlock = resetLink is null
            ? string.Empty
            : $"<p><a href=\"{WebUtility.HtmlEncode(resetLink)}\">{UserEmailResources.Get("ForgotPassword.LinkText")}</a></p>";

        return $"<p>{UserEmailResources.Get("ForgotPassword.Intro")}</p>"
            + linkBlock
            + $"<p>{UserEmailResources.Plural("ForgotPassword.Code", Settings.TokenLifetimeMinutes, $"<strong>{WebUtility.HtmlEncode(token)}</strong>", minutes)}</p>"
            + $"<p>{UserEmailResources.Get("ForgotPassword.Ignore")}</p>";
    }

    /// <summary>
    /// Builds the prefilled reset URL, or returns <see langword="null"/> when
    /// <see cref="PasswordResetSettings.ResetUrl"/> is unconfigured (the email then degrades to the
    /// token alone rather than shipping a broken link).
    /// </summary>
    /// <param name="email">The normalized address the token was issued for.</param>
    /// <param name="token">The raw single-use token.</param>
    /// <returns>The reset URL, or <see langword="null"/>.</returns>
    /// <remarks>
    /// SECURITY: the address and the single-use token ride in the URL FRAGMENT, not the query
    /// string. A fragment is never sent to a server, so the live token stays out of ingress access
    /// logs, out of request telemetry (<c>url.query</c> is exported unredacted), and out of any
    /// <c>Referer</c> the page emits. The reset page reads it from <c>location.hash</c> and scrubs
    /// it from the address bar.
    /// </remarks>
    protected virtual string? ComposeResetLink(string email, string token) =>
        string.IsNullOrWhiteSpace(Settings.ResetUrl)
            ? null
            : $"{Settings.ResetUrl}#email={Uri.EscapeDataString(email)}&token={Uri.EscapeDataString(token)}";

    [LoggerMessage(Level = LogLevel.Information, Message = "Password reset requested for user {UserId}; reset email sent")]
    private static partial void PasswordResetRequested(ILogger logger, UserIdentifierType userId);

    [LoggerMessage(Level = LogLevel.Error, Message = "A password reset request could not be scheduled; no reset email will be sent for it")]
    private static partial void PasswordResetScheduleFailed(ILogger logger);

    // No address and no account id: the reset endpoints answer identically whether or not the
    // address exists, and the log must not become the enumeration oracle the responses are not.
    [LoggerMessage(Level = LogLevel.Information, Message = "Password reset request not actioned ({Reason})")]
    private static partial void PasswordResetRejected(ILogger logger, string reason);
}
