using AwesomeAssertions;
using FluentValidation.TestHelper;
using MMCA.Common.Application.Auth.Validation;
using MMCA.Common.Shared.Auth.Requests;

namespace MMCA.Common.Application.Tests.Auth.Validation;

public sealed class LoginRequestValidatorTests
{
    private readonly LoginRequestValidator _validator = new();

    // -- Wire codes: each rule answers under its own Login.* code --
    [Theory]
    [InlineData("", "password123", "Login.Email.Required")]
    [InlineData("not-an-email", "password123", "Login.Email.Invalid")]
    [InlineData("test@example.com", "", "Login.Password.Required")]
    public void Validate_EachRule_FailsUnderItsNamespacedCode(string email, string password, string expectedCode) =>
        _validator.TestValidate(new LoginRequest(email, password))
            .Errors.Select(e => e.ErrorCode).Should().Contain(expectedCode);

    // ── Email ──
    [Fact]
    public void Validate_WhenEmailEmpty_HasValidationError()
    {
        var request = new LoginRequest(string.Empty, "password123");

        TestValidationResult<LoginRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.Email)
            .WithErrorMessage("Email is required.");
    }

    [Fact]
    public void Validate_WhenEmailInvalid_HasValidationError()
    {
        var request = new LoginRequest("not-an-email", "password123");

        TestValidationResult<LoginRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.Email)
            .WithErrorMessage("A valid email address is required.");
    }

    // ── Password ──
    [Fact]
    public void Validate_WhenPasswordEmpty_HasValidationError()
    {
        var request = new LoginRequest("test@example.com", string.Empty);

        TestValidationResult<LoginRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.Password)
            .WithErrorMessage("Password is required.");
    }

    // -- Length bounds (AUTH-203) --
    [Fact]
    public void Validate_WhenEmailLongerThanTheRegistrationBound_HasValidationError()
    {
        var local = new string('a', LoginRequestValidator.EmailMaxLength);
        var request = new LoginRequest($"{local}@example.com", "password123");

        TestValidationResult<LoginRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.Email)
            .WithErrorMessage($"Email cannot be longer than {LoginRequestValidator.EmailMaxLength} characters.");
    }

    [Fact]
    public void Validate_WhenPasswordLongerThanTheBound_HasValidationError()
    {
        var request = new LoginRequest("test@example.com", new string('p', LoginRequestValidator.PasswordMaxLength + 1));

        TestValidationResult<LoginRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.Password)
            .WithErrorMessage($"Password cannot be longer than {LoginRequestValidator.PasswordMaxLength} characters.");
    }

    [Fact]
    public void Validate_APasswordAtTheLongestSettableLength_IsNotRefused()
    {
        var request = new LoginRequest("test@example.com", new string('p', MMCA.Common.Shared.Auth.PasswordComplexity.MaximumLength));

        _validator.TestValidate(request).ShouldNotHaveValidationErrorFor(x => x.Password);
        LoginRequestValidator.PasswordMaxLength.Should().BeGreaterThan(MMCA.Common.Shared.Auth.PasswordComplexity.MaximumLength);
    }

    [Fact]
    public void Validate_WhenTwoFactorCodeLongerThanTheBound_HasValidationError()
    {
        var request = new LoginRequest("test@example.com", "password123")
        {
            TwoFactorCode = new string('1', TwoFactorCodeRequestValidator.MaxCodeLength + 1),
        };

        TestValidationResult<LoginRequest> result = _validator.TestValidate(request);

        result.ShouldHaveValidationErrorFor(x => x.TwoFactorCode)
            .WithErrorMessage("The two-factor code is not valid.");
    }

    [Fact]
    public void Validate_WhenTwoFactorCodeAbsentOrWithinTheBound_NoCodeError()
    {
        _validator.TestValidate(new LoginRequest("test@example.com", "password123"))
            .ShouldNotHaveValidationErrorFor(x => x.TwoFactorCode);
        _validator.TestValidate(new LoginRequest("test@example.com", "password123") { TwoFactorCode = "123456" })
            .ShouldNotHaveValidationErrorFor(x => x.TwoFactorCode);
    }

    // ── Valid request ──
    [Fact]
    public void Validate_WhenValid_NoErrors()
    {
        var request = new LoginRequest("test@example.com", "password123");

        TestValidationResult<LoginRequest> result = _validator.TestValidate(request);

        result.ShouldNotHaveAnyValidationErrors();
    }
}
