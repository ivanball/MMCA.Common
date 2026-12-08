using AwesomeAssertions;
using FluentValidation.TestHelper;
using MMCA.Common.Application.Auth.Validation;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Tests.Auth.Validation;

/// <summary>
/// Security fix 2026-12-03 item A1: the confirm request's two optional proofs. A token-only request
/// stays valid, a new password that claims the account obeys the same rules as a password reset, and
/// the two proofs are not combined.
/// </summary>
public sealed class ConfirmEmailRequestValidatorTests
{
    private const string Email = "owner@example.com";
    private const string Token = "confirm-token";

    private readonly ConfirmEmailRequestValidator _validator = new();
    private readonly ResetPasswordRequestValidator _reset = new();

    [Fact]
    public void Validate_TokenOnly_IsValid() =>
        _validator.TestValidate(new ConfirmEmailRequest(Email, Token)).ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void Validate_WithACurrentPassword_IsValid() =>
        _validator.TestValidate(new ConfirmEmailRequest(Email, Token) { CurrentPassword = "whatever-it-was" })
            .ShouldNotHaveAnyValidationErrors();

    [Theory]
    [InlineData("Owner-Claimed-Pass2!")]
    [InlineData("short1!")]
    [InlineData("alllowercasepassword")]
    [InlineData("NoDigitsOrSymbols")]
    [InlineData("12345678901234")]
    public void Validate_NewPassword_FollowsTheSameRulesAsAPasswordReset(string candidate)
    {
        var confirm = _validator.TestValidate(new ConfirmEmailRequest(Email, Token) { NewPassword = candidate });
        var reset = _reset.TestValidate(new ResetPasswordRequest(Email, Token, candidate));

        var confirmRejects = confirm.Errors.Exists(e => e.PropertyName == nameof(ConfirmEmailRequest.NewPassword));
        var resetRejects = reset.Errors.Exists(e => e.PropertyName == nameof(ResetPasswordRequest.NewPassword));
        confirmRejects.Should().Be(resetRejects, "a claiming password must meet exactly the reset rules");
    }

    [Fact]
    public void Validate_AWeakNewPassword_IsRejected() =>
        _validator.TestValidate(new ConfirmEmailRequest(Email, Token) { NewPassword = "weak" })
            .ShouldHaveValidationErrorFor(x => x.NewPassword);

    [Fact]
    public void Validate_AStrongNewPassword_IsValid() =>
        _validator.TestValidate(new ConfirmEmailRequest(Email, Token) { NewPassword = "Owner-Claimed-Pass2!" })
            .ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void Validate_BothProofsTogether_IsRejected() =>
        _validator.TestValidate(new ConfirmEmailRequest(Email, Token)
        {
            CurrentPassword = "whatever-it-was",
            NewPassword = "Owner-Claimed-Pass2!",
        }).ShouldHaveValidationErrorFor(x => x.NewPassword)
            .WithErrorCode("ConfirmEmail.NewPassword.NotAllowed");

    [Fact]
    public void Validate_AWeakNewPassword_FailsUnderTheConfirmEmailPrefix() =>
        _validator.TestValidate(new ConfirmEmailRequest(Email, Token) { NewPassword = "abcdefg1!" })
            .ShouldHaveValidationErrorFor(x => x.NewPassword)
            .WithErrorCode("ConfirmEmail.NewPassword.Uppercase");
}
