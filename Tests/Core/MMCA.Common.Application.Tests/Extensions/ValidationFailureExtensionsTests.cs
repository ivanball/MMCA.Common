using AwesomeAssertions;
using FluentValidation;
using FluentValidation.Results;
using MMCA.Common.Application.Extensions;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Application.Tests.Extensions;

public class ValidationFailureExtensionsTests
{
    // ── ToErrors ──
    [Fact]
    public void ToErrors_MapsFailuresToErrors()
    {
        var result = new ValidationResult(
        [
            new ValidationFailure("Name", "Name is required") { ErrorCode = "NotEmpty" },
            new ValidationFailure("Price", "Price must be positive") { ErrorCode = "GreaterThan" },
        ]);

        var errors = result.ToErrors("Product").ToList();

        errors.Should().HaveCount(2);
        errors[0].Code.Should().Be("NotEmpty");
        errors[0].Message.Should().Be("Name is required");
        errors[0].Source.Should().Be("Product");
        errors[0].Target.Should().Be("Name");
        errors[0].Type.Should().Be(ErrorType.Validation);
    }

    [Fact]
    public void ToErrors_EmptyResult_ReturnsEmptyCollection()
    {
        var result = new ValidationResult();
        result.ToErrors("Entity").Should().BeEmpty();
    }

    [Fact]
    public void ToErrors_SingleFailure_ReturnsSingleError()
    {
        var result = new ValidationResult(
        [
            new ValidationFailure("Email", "Invalid email") { ErrorCode = "User.Email.Invalid" },
        ]);

        var errors = result.ToErrors("User").ToList();

        errors.Should().ContainSingle();
        errors[0].Code.Should().Be("User.Email.Invalid");
        errors[0].Target.Should().Be("Email");
    }

    // ── Default FluentValidation codes never reach the wire ──
    [Fact]
    public void ToErrors_NotEmptyFailureOnEmail_YieldsEmailRequired()
    {
        var validator = new InlineValidator<EmailModel>();
        validator.RuleFor(x => x.Email).NotEmpty();

        var errors = validator.Validate(new EmailModel { Email = string.Empty }).ToErrors("Register").ToList();

        errors.Should().ContainSingle().Which.Code.Should().Be("Email.Required");
    }

    [Theory]
    [InlineData("NotEmptyValidator", "Required")]
    [InlineData("NotNullValidator", "Required")]
    [InlineData("MaximumLengthValidator", "MaxLength")]
    [InlineData("MinimumLengthValidator", "MinLength")]
    [InlineData("LengthValidator", "Length")]
    [InlineData("ExactLengthValidator", "Length")]
    [InlineData("EmailValidator", "Email")]
    [InlineData("RegularExpressionValidator", "Format")]
    [InlineData("PredicateValidator", "Invalid")]
    [InlineData("AsyncPredicateValidator", "Invalid")]
    [InlineData("GreaterThanValidator", "GreaterThan")]
    [InlineData("GreaterThanOrEqualValidator", "GreaterThanOrEqual")]
    [InlineData("LessThanValidator", "LessThan")]
    [InlineData("LessThanOrEqualValidator", "LessThanOrEqual")]
    [InlineData("InclusiveBetweenValidator", "Range")]
    [InlineData("ExclusiveBetweenValidator", "Range")]
    [InlineData("EnumValidator", "Enum")]
    [InlineData("SomeCustomValidator", "SomeCustom")]
    public void ToErrors_DefaultFluentValidationCode_IsSynthesizedFromPropertyAndRule(string defaultCode, string rule)
    {
        var result = new ValidationResult(
        [
            new ValidationFailure("Address.City", "msg") { ErrorCode = defaultCode },
        ]);

        var error = result.ToErrors("Order").Single();

        error.Code.Should().Be($"Address.City.{rule}");
        error.Target.Should().Be("Address.City");
    }

    [Fact]
    public void ToErrors_DefaultCodeOnAModelLevelRule_IsTheRuleWordAlone()
    {
        var result = new ValidationResult(
        [
            new ValidationFailure(string.Empty, "msg") { ErrorCode = "PredicateValidator" },
        ]);

        result.ToErrors("Order").Single().Code.Should().Be("Invalid");
    }

    [Fact]
    public void ToErrors_ExplicitCode_PassesThroughUnchanged()
    {
        var validator = new InlineValidator<EmailModel>();
        validator.RuleFor(x => x.Email).NotEmpty().WithErrorCode("Register.Email.Required");

        var errors = validator.Validate(new EmailModel { Email = string.Empty }).ToErrors("Register").ToList();

        errors.Should().ContainSingle().Which.Code.Should().Be("Register.Email.Required");
    }

    public sealed class EmailModel
    {
        public string Email { get; set; } = string.Empty;
    }
}
