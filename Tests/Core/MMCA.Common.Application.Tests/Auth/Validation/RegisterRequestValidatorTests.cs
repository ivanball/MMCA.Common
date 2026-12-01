using AwesomeAssertions;
using FluentValidation.TestHelper;
using MMCA.Common.Application.Auth.Validation;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Tests.Auth.Validation;

/// <summary>
/// The framework registration validator is the union of the copies MMCA.ADC and MMCA.Store carried:
/// the domain-aligned email format check, a 100-character bound on email and names, the strong
/// password policy, the optional address, and one <c>Register.{Field}.{Rule}</c> code per rule.
/// </summary>
public sealed class RegisterRequestValidatorTests
{
    private const string ValidPassword = "Password1!";

    private readonly RegisterRequestValidator _validator = new();

    private static RegisterRequest Request(
        string email = "jane@example.com",
        string password = ValidPassword,
        string firstName = "Jane",
        string lastName = "Doe",
        Address? address = null) => new(email, password, firstName, lastName, address);

    [Fact]
    public void Validate_WithAValidRequest_Passes() =>
        _validator.TestValidate(Request()).ShouldNotHaveAnyValidationErrors();

    [Fact]
    public void Validate_WithAValidRequestAndAddress_Passes() =>
        _validator.TestValidate(Request(address: Address.Create("1 Main St", null, "Springfield", "IL", "62701", "US").Value))
            .ShouldNotHaveAnyValidationErrors();

    [Theory]
    [InlineData("", "Register.Email.Required")]
    [InlineData("not-an-email", "Register.Email.Invalid")]
    public void Validate_WithAMissingOrMalformedEmail_FailsUnderItsCode(string email, string expectedCode) =>
        _validator.TestValidate(Request(email: email))
            .ShouldHaveValidationErrorFor(x => x.Email)
            .WithErrorCode(expectedCode);

    [Fact]
    public void Validate_WithAnEmailOverTheBound_FailsUnderTheMaxLengthCode()
    {
        // 101 characters: one over RegisterRequestValidator.EmailMaxLength.
        var email = new string('a', RegisterRequestValidator.EmailMaxLength - 8) + "@test.com";

        _validator.TestValidate(Request(email: email))
            .ShouldHaveValidationErrorFor(x => x.Email)
            .WithErrorCode("Register.Email.MaxLength");
    }

    [Theory]
    [InlineData("", "Register.Password.Required")]
    [InlineData("Pa1!", "Register.Password.MinLength")]
    [InlineData("password1!", "Register.Password.Uppercase")]
    [InlineData("PASSWORD1!", "Register.Password.Lowercase")]
    [InlineData("Password!!", "Register.Password.Digit")]
    [InlineData("Password12", "Register.Password.SpecialCharacter")]
    [InlineData("écoleab1!", "Register.Password.Uppercase")]
    public void Validate_WithAWeakPassword_FailsUnderItsCode(string password, string expectedCode) =>
        _validator.TestValidate(Request(password: password))
            .ShouldHaveValidationErrorFor(x => x.Password)
            .WithErrorCode(expectedCode);

    [Fact]
    public void Validate_WithAPasswordOverTheBound_FailsUnderTheMaxLengthCode() =>
        _validator.TestValidate(Request(password: "Aa1!" + new string('a', 125)))
            .ShouldHaveValidationErrorFor(x => x.Password)
            .WithErrorCode("Register.Password.MaxLength");

    [Theory]
    [InlineData("Abcdef1!")]
    [InlineData("Zz9 zzzz")]
    [InlineData("Écoleab1!")]
    public void Validate_WithAPasswordMeetingEveryClass_Passes(string password) =>
        _validator.TestValidate(Request(password: password)).ShouldNotHaveValidationErrorFor(x => x.Password);

    [Fact]
    public void Validate_WithANameMissingOrOverTheBound_FailsUnderItsCode()
    {
        var tooLong = new string('A', RegisterRequestValidator.NameMaxLength + 1);

        _validator.TestValidate(Request(firstName: string.Empty))
            .ShouldHaveValidationErrorFor(x => x.FirstName).WithErrorCode("Register.FirstName.Required");
        _validator.TestValidate(Request(firstName: tooLong))
            .ShouldHaveValidationErrorFor(x => x.FirstName).WithErrorCode("Register.FirstName.MaxLength");
        _validator.TestValidate(Request(lastName: string.Empty))
            .ShouldHaveValidationErrorFor(x => x.LastName).WithErrorCode("Register.LastName.Required");
        _validator.TestValidate(Request(lastName: tooLong))
            .ShouldHaveValidationErrorFor(x => x.LastName).WithErrorCode("Register.LastName.MaxLength");
    }

    [Fact]
    public void Validate_WithEveryFieldEmpty_ReportsEachRequiredField()
    {
        var result = _validator.TestValidate(new RegisterRequest(string.Empty, string.Empty, string.Empty, string.Empty));

        result.Errors.Select(e => e.ErrorCode).Should().Contain(
        [
            "Register.Email.Required",
            "Register.Password.Required",
            "Register.FirstName.Required",
            "Register.LastName.Required",
        ]);
    }
}
