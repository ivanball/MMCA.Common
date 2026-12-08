using System.Globalization;
using FluentValidation;
using MMCA.Common.Domain.Notifications.PushNotifications;
using MMCA.Common.Domain.Notifications.PushNotifications.Invariants;
using MMCA.Common.Shared.Notifications;
using MMCA.Common.Shared.Notifications.PushNotifications;

namespace MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;

/// <summary>
/// FluentValidation validator for <see cref="SendPushNotificationRequest"/>.
/// </summary>
public sealed class SendPushNotificationRequestValidator : AbstractValidator<SendPushNotificationRequest>
{
    public SendPushNotificationRequestValidator()
    {
        RuleFor(x => x.Title)
            .NotEmpty().WithMessage("Notification title is required.").WithErrorCode("SendPushNotification.Title.Required")
            .MaximumLength(PushNotificationInvariants.TitleMaxLength)
            .WithMessage(string.Create(CultureInfo.InvariantCulture, $"Notification title cannot exceed {PushNotificationInvariants.TitleMaxLength} characters.")).WithErrorCode("SendPushNotification.Title.MaxLength");

        RuleFor(x => x.Body)
            .NotEmpty().WithMessage("Notification body is required.").WithErrorCode("SendPushNotification.Body.Required")
            .MaximumLength(PushNotificationInvariants.BodyMaxLength)
            .WithMessage(string.Create(CultureInfo.InvariantCulture, $"Notification body cannot exceed {PushNotificationInvariants.BodyMaxLength} characters.")).WithErrorCode("SendPushNotification.Body.MaxLength");

        // The scope key stays optional: a null or blank one is an unscoped send (the factory
        // normalizes blank to null). A present one must have the shape every client scope filter and
        // the hub's default channel-key pattern expect, or the notification reaches no scoped reader.
        RuleFor(x => x.ScopeKey)
            .MaximumLength(PushNotification.ScopeKeyMaxLength)
            .WithMessage(string.Create(CultureInfo.InvariantCulture, $"Notification scope key cannot exceed {PushNotification.ScopeKeyMaxLength} characters.")).WithErrorCode("SendPushNotification.ScopeKey.MaxLength");

        RuleFor(x => x.ScopeKey)
            .Must(NotificationScopeKey.IsValid)
            .When(x => !string.IsNullOrWhiteSpace(x.ScopeKey))
            .WithMessage($"Notification scope key must have the form {NotificationScopeKey.EventPrefix}:{{id}} or {NotificationScopeKey.SessionPrefix}:{{id}}.").WithErrorCode("SendPushNotification.ScopeKey.Invalid");
    }
}
