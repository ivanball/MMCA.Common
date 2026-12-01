using AwesomeAssertions;
using FluentValidation.TestHelper;
using MMCA.Common.Application.Auth.Validation;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Tests.Auth.Validation;

/// <summary>
/// The framework change-password validator is the union of the copies MMCA.ADC and MMCA.Store
/// carried: a required current password and the strong password policy on the new one, each rule
/// under its own <c>ChangePassword.{Field}.{Rule}</c> code.
/// </summary>
public sealed class ChangePasswordRequestValidatorTests
{
    private const string ValidPassword = "NewPassword1!";

    private readonly ChangePasswordRequestValidator _validator = new();

    [Fact]
    public void Validate_WithAValidRequest_Passes() =>
        _validator.TestValidate(new ChangePasswordRequest("OldPassword1!", ValidPassword)).ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void Validate_WithNoCurrentPassword_FailsUnderItsCode() =>
        _validator.TestValidate(new ChangePasswordRequest(string.Empty, ValidPassword))
            .ShouldHaveValidationErrorFor(x => x.CurrentPassword)
            .WithErrorCode("ChangePassword.CurrentPassword.Required");

    [Theory]
    [InlineData("", "ChangePassword.NewPassword.Required")]
    [InlineData("Pa1!", "ChangePassword.NewPassword.MinLength")]
    [InlineData("password1!", "ChangePassword.NewPassword.Uppercase")]
    [InlineData("PASSWORD1!", "ChangePassword.NewPassword.Lowercase")]
    [InlineData("Password!!", "ChangePassword.NewPassword.Digit")]
    [InlineData("Password12", "ChangePassword.NewPassword.SpecialCharacter")]
    [InlineData("Password1中", "ChangePassword.NewPassword.SpecialCharacter")]
    public void Validate_WithAWeakNewPassword_FailsUnderItsCode(string newPassword, string expectedCode) =>
        _validator.TestValidate(new ChangePasswordRequest("OldPassword1!", newPassword))
            .ShouldHaveValidationErrorFor(x => x.NewPassword)
            .WithErrorCode(expectedCode);

    [Fact]
    public void Validate_WithANewPasswordOverTheBound_FailsUnderTheMaxLengthCode() =>
        _validator.TestValidate(new ChangePasswordRequest("OldPassword1!", "Aa1!" + new string('a', 125)))
            .ShouldHaveValidationErrorFor(x => x.NewPassword)
            .WithErrorCode("ChangePassword.NewPassword.MaxLength");

    [Theory]
    [InlineData("Abcdef1!")]
    [InlineData("Zz9 zzzz")]
    [InlineData("Écoleab1!")]
    public void Validate_WithANewPasswordMeetingEveryClass_Passes(string newPassword) =>
        _validator.TestValidate(new ChangePasswordRequest("OldPassword1!", newPassword))
            .ShouldNotHaveValidationErrorFor(x => x.NewPassword);

    [Fact]
    public void Validate_WithBothFieldsEmpty_ReportsBothRequiredCodes() =>
        _validator.TestValidate(new ChangePasswordRequest(string.Empty, string.Empty))
            .Errors.Select(e => e.ErrorCode).Should().Contain(
            [
                "ChangePassword.CurrentPassword.Required",
                "ChangePassword.NewPassword.Required",
            ]);
}
