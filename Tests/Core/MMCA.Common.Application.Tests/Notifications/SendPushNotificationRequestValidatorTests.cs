using System.Globalization;
using FluentValidation.TestHelper;
using MMCA.Common.Application.Notifications.PushNotifications.UseCases.Send;
using MMCA.Common.Domain.Notifications.PushNotifications;
using MMCA.Common.Domain.Notifications.PushNotifications.Invariants;
using MMCA.Common.Shared.Notifications;
using MMCA.Common.Shared.Notifications.PushNotifications;

namespace MMCA.Common.Application.Tests.Notifications;

public sealed class SendPushNotificationRequestValidatorTests
{
    private readonly SendPushNotificationRequestValidator _validator = new();

    // ── Title ──
    [Fact]
    public void Validate_WhenTitleEmpty_HasValidationError()
    {
        var request = new SendPushNotificationRequest(string.Empty, "Valid body");

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.Title)
            .WithErrorMessage("Notification title is required.");
    }

    [Fact]
    public void Validate_WhenTitleExceedsMaxLength_HasValidationError()
    {
        string longTitle = new('A', PushNotificationInvariants.TitleMaxLength + 1);
        var request = new SendPushNotificationRequest(longTitle, "Valid body");

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.Title)
            .WithErrorMessage(string.Create(CultureInfo.InvariantCulture, $"Notification title cannot exceed {PushNotificationInvariants.TitleMaxLength} characters."));
    }

    [Fact]
    public void Validate_WhenTitleAtMaxLength_NoTitleError()
    {
        string maxTitle = new('A', PushNotificationInvariants.TitleMaxLength);
        var request = new SendPushNotificationRequest(maxTitle, "Valid body");

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldNotHaveValidationErrorFor(x => x.Title);
    }

    // ── Body ──
    [Fact]
    public void Validate_WhenBodyEmpty_HasValidationError()
    {
        var request = new SendPushNotificationRequest("Valid title", string.Empty);

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.Body)
            .WithErrorMessage("Notification body is required.");
    }

    [Fact]
    public void Validate_WhenBodyExceedsMaxLength_HasValidationError()
    {
        string longBody = new('B', PushNotificationInvariants.BodyMaxLength + 1);
        var request = new SendPushNotificationRequest("Valid title", longBody);

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.Body)
            .WithErrorMessage(string.Create(CultureInfo.InvariantCulture, $"Notification body cannot exceed {PushNotificationInvariants.BodyMaxLength} characters."));
    }

    [Fact]
    public void Validate_WhenBodyAtMaxLength_NoBodyError()
    {
        string maxBody = new('B', PushNotificationInvariants.BodyMaxLength);
        var request = new SendPushNotificationRequest("Valid title", maxBody);

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldNotHaveValidationErrorFor(x => x.Body);
    }

    // ── Scope key ──
    [Fact]
    public void Validate_WhenScopeKeyExceedsMaxLength_HasValidationError()
    {
        string longScopeKey = new('S', PushNotification.ScopeKeyMaxLength + 1);
        var request = new SendPushNotificationRequest("Valid title", "Valid body") { ScopeKey = longScopeKey };

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.ScopeKey)
            .WithErrorMessage(string.Create(CultureInfo.InvariantCulture, $"Notification scope key cannot exceed {PushNotification.ScopeKeyMaxLength} characters."));
    }

    [Fact]
    public void Validate_WhenScopeKeyAtMaxLength_NoScopeKeyError()
    {
        string maxScopeKey = NotificationScopeKey.EventPrefix + ":"
            + new string('1', PushNotification.ScopeKeyMaxLength - NotificationScopeKey.EventPrefix.Length - 1);
        var request = new SendPushNotificationRequest("Valid title", "Valid body") { ScopeKey = maxScopeKey };

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldNotHaveValidationErrorFor(x => x.ScopeKey);
    }

    [Fact]
    public void Validate_WhenScopeKeyNull_NoScopeKeyError()
    {
        var request = new SendPushNotificationRequest("Valid title", "Valid body");

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldNotHaveValidationErrorFor(x => x.ScopeKey);
    }

    // NTF-104: a present scope key must have the canonical shape.
    [Theory]
    [InlineData("Event:1")]
    [InlineData("event:1 ")]
    [InlineData("sponsor:1")]
    [InlineData("event:1\n")]
    public void Validate_WhenScopeKeyIsMalformed_HasValidationError(string scopeKey)
    {
        var request = new SendPushNotificationRequest("Valid title", "Valid body") { ScopeKey = scopeKey };

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.ScopeKey)
            .WithErrorMessage("Notification scope key must have the form event:{id} or session:{id}.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("session:7")]
    public void Validate_WhenScopeKeyIsBlankOrWellFormed_NoScopeKeyError(string scopeKey)
    {
        var request = new SendPushNotificationRequest("Valid title", "Valid body") { ScopeKey = scopeKey };

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldNotHaveValidationErrorFor(x => x.ScopeKey);
    }

    // ── Valid request ──
    [Fact]
    public void Validate_WhenValid_NoErrors()
    {
        var request = new SendPushNotificationRequest("Alert", "Something happened") { ScopeKey = "event:2" };

        TestValidationResult<SendPushNotificationRequest> result = _validator.TestValidate(request);

        result.ShouldNotHaveAnyValidationErrors();
    }
}
