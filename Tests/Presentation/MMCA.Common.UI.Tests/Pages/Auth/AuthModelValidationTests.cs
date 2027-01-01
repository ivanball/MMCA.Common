using System.ComponentModel.DataAnnotations;
using AwesomeAssertions;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Resources;

namespace MMCA.Common.UI.Tests.Pages.Auth;

/// <summary>
/// DataAnnotations validation for the Login/Register EditForm models (rubric §24): client rules mirror
/// the server (required, email format, password complexity, password match) so the two agree.
/// </summary>
public sealed class AuthModelValidationTests
{
    /// <summary>An internationalized local part (an e-acute), which the API accepts and stores.</summary>
    private const string InternationalEmail = "josé@example.com";

    private static List<ValidationResult> Validate(object model)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(model, new ValidationContext(model), results, validateAllProperties: true);
        return results;
    }

    // Run 19 N1: the auth forms now render the email as a text input, so the browser no longer refuses
    // a non-ASCII local part; the client-side DataAnnotations rule must not refuse it either.
    [Theory]
    [InlineData(nameof(RegisterModel))]
    [InlineData(nameof(LoginModel))]
    [InlineData(nameof(ForgotPasswordModel))]
    [InlineData(nameof(ResetPasswordModel))]
    public void EmailWithAnInternationalizedLocalPart_PassesTheEmailRule(string modelName)
    {
        object model = modelName switch
        {
            nameof(RegisterModel) => new RegisterModel { Email = InternationalEmail },
            nameof(LoginModel) => new LoginModel { Email = InternationalEmail },
            nameof(ForgotPasswordModel) => new ForgotPasswordModel { Email = InternationalEmail },
            nameof(ResetPasswordModel) => new ResetPasswordModel { Email = InternationalEmail },
            _ => throw new ArgumentOutOfRangeException(nameof(modelName), modelName, "Unknown model."),
        };

        Validate(model).SelectMany(r => r.MemberNames).Should().NotContain("Email");
    }

    // The server refuses an address without a dotted domain, so the form must refuse it too, with its
    // own localized message rather than the server's.
    [Fact]
    public void RegisterModel_EmailWithoutADottedDomain_FailsWithTheLocalizedMessage()
    {
        var failure = Validate(new RegisterModel { Email = "a@b" })
            .Should().ContainSingle(r => r.MemberNames.Contains(nameof(RegisterModel.Email))).Which;

        failure.ErrorMessage.Should().Be(AuthFieldMessages.EmailInvalid);
    }

    [Fact]
    public void RegisterModel_FullyValid_PassesValidation()
    {
        var model = new RegisterModel
        {
            FirstName = "Ada",
            LastName = "Lovelace",
            Email = "ada@example.com",
            Password = "Str0ng!pass",
            ConfirmPassword = "Str0ng!pass",
        };

        Validate(model).Should().BeEmpty();
    }

    [Fact]
    public void RegisterModel_Empty_ReportsRequiredFields()
    {
        var members = Validate(new RegisterModel()).SelectMany(r => r.MemberNames).ToList();

        members.Should().Contain([nameof(RegisterModel.FirstName), nameof(RegisterModel.LastName), nameof(RegisterModel.Email), nameof(RegisterModel.Password), nameof(RegisterModel.ConfirmPassword)]);
    }

    [Fact]
    public void RegisterModel_MismatchedPasswords_FailsOnConfirmPassword()
    {
        var model = new RegisterModel
        {
            FirstName = "Ada",
            LastName = "Lovelace",
            Email = "ada@example.com",
            Password = "Str0ng!pass",
            ConfirmPassword = "different!1A",
        };

        Validate(model).Should().ContainSingle()
            .Which.MemberNames.Should().Contain(nameof(RegisterModel.ConfirmPassword));
    }

    [Theory]
    [InlineData("alllower1!")] // no uppercase
    [InlineData("ALLUPPER1!")] // no lowercase
    [InlineData("NoDigits!!")] // no digit
    [InlineData("NoSpecial1")] // no special char
    [InlineData("Ab1!")] // too short
    public void RegisterModel_WeakPassword_FailsComplexity(string password)
    {
        var model = new RegisterModel
        {
            FirstName = "Ada",
            LastName = "Lovelace",
            Email = "ada@example.com",
            Password = password,
            ConfirmPassword = password,
        };

        Validate(model).SelectMany(r => r.MemberNames).Should().Contain(nameof(RegisterModel.Password));
    }

    [Fact]
    public void RegisterModel_StrongEightCharPassword_PassesComplexity()
    {
        var model = new RegisterModel
        {
            FirstName = "Ada",
            LastName = "Lovelace",
            Email = "ada@example.com",
            Password = "short1!A",
            ConfirmPassword = "short1!A",
        };

        Validate(model).Should().BeEmpty();
    }

    [Fact]
    public void RegisterModel_InvalidEmail_FailsOnEmail()
    {
        var model = new RegisterModel
        {
            FirstName = "Ada",
            LastName = "Lovelace",
            Email = "not-an-email",
            Password = "Str0ng!pass",
            ConfirmPassword = "Str0ng!pass",
        };

        Validate(model).SelectMany(r => r.MemberNames).Should().Contain(nameof(RegisterModel.Email));
    }

    // The server caps a password at 128 characters (CommonValidationRules PasswordRules /
    // StrongPasswordRules), so the client has to say the same thing rather than let the form submit
    // something the API will refuse.
    [Fact]
    public void RegisterModel_OverlongPassword_FailsOnPassword()
    {
        var password = LongPassword(129);
        var model = new RegisterModel
        {
            FirstName = "Ada",
            LastName = "Lovelace",
            Email = "ada@example.com",
            Password = password,
            ConfirmPassword = password,
        };

        Validate(model).SelectMany(r => r.MemberNames).Should().Contain(nameof(RegisterModel.Password));
    }

    [Fact]
    public void RegisterModel_PasswordAtTheLimit_PassesValidation()
    {
        var password = LongPassword(128);
        var model = new RegisterModel
        {
            FirstName = "Ada",
            LastName = "Lovelace",
            Email = "ada@example.com",
            Password = password,
            ConfirmPassword = password,
        };

        Validate(model).Should().BeEmpty("128 characters is the server's maximum, not one past it");
    }

    [Fact]
    public void ResetPasswordModel_OverlongPassword_FailsOnNewPassword()
    {
        var password = LongPassword(129);
        var model = new ResetPasswordModel
        {
            Email = "ada@example.com",
            Token = "reset-token",
            NewPassword = password,
            ConfirmPassword = password,
        };

        Validate(model).SelectMany(r => r.MemberNames).Should().Contain(nameof(ResetPasswordModel.NewPassword));
    }

    [Fact]
    public void ResetPasswordModel_PasswordAtTheLimit_PassesValidation()
    {
        var password = LongPassword(128);
        var model = new ResetPasswordModel
        {
            Email = "ada@example.com",
            Token = "reset-token",
            NewPassword = password,
            ConfirmPassword = password,
        };

        Validate(model).Should().BeEmpty("128 characters is the server's maximum, not one past it");
    }

    /// <summary>A complexity-satisfying password of exactly the requested length.</summary>
    private static string LongPassword(int length) => "Aa1!" + new string('x', length - 4);
    [Fact]
    public void LoginModel_Valid_PassesValidation() =>
        Validate(new LoginModel { Email = "ada@example.com", Password = "anything" }).Should().BeEmpty();

    [Fact]
    public void LoginModel_Empty_ReportsRequiredFields()
    {
        var members = Validate(new LoginModel()).SelectMany(r => r.MemberNames).ToList();

        members.Should().Contain([nameof(LoginModel.Email), nameof(LoginModel.Password)]);
    }
}
