using AwesomeAssertions;
using FluentValidation.TestHelper;
using MMCA.Common.Application.Validation;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Application.Tests.Validation;

public sealed class CommonValidationRulesTests
{
    // ── RequiredStringRules ──
    [Fact]
    public void RequiredStringRules_WhenEmpty_HasValidationError()
    {
        var validator = new RequiredStringRules<TestStringModel>(x => x.Name, "Name", 50);
        var model = new TestStringModel { Name = string.Empty };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorMessage("You must enter a Name");
    }

    [Fact]
    public void RequiredStringRules_WhenTooLong_HasValidationError()
    {
        var validator = new RequiredStringRules<TestStringModel>(x => x.Name, "Name", 5);
        var model = new TestStringModel { Name = "123456" };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorMessage("Name cannot be longer than 5 characters");
    }

    [Fact]
    public void RequiredStringRules_WhenValid_NoErrors()
    {
        var validator = new RequiredStringRules<TestStringModel>(x => x.Name, "Name", 50);
        var model = new TestStringModel { Name = "Valid Name" };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.Name);
    }

    // ── OptionalStringRules ──
    [Fact]
    public void OptionalStringRules_WhenTooLong_HasValidationError()
    {
        var validator = new OptionalStringRules<TestOptionalStringModel>(x => x.Description, "Description", 5);
        var model = new TestOptionalStringModel { Description = "123456" };

        TestValidationResult<TestOptionalStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Description)
            .WithErrorMessage("Description cannot be longer than 5 characters");
    }

    [Fact]
    public void OptionalStringRules_WhenNull_NoErrors()
    {
        var validator = new OptionalStringRules<TestOptionalStringModel>(x => x.Description, "Description", 50);
        var model = new TestOptionalStringModel { Description = null };

        TestValidationResult<TestOptionalStringModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.Description);
    }

    [Fact]
    public void OptionalStringRules_WhenEmpty_NoErrors()
    {
        var validator = new OptionalStringRules<TestOptionalStringModel>(x => x.Description, "Description", 50);
        var model = new TestOptionalStringModel { Description = string.Empty };

        TestValidationResult<TestOptionalStringModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.Description);
    }

    // ── EmailRules ──
    [Fact]
    public void EmailRules_WhenEmpty_HasValidationError()
    {
        var validator = new EmailRules<TestStringModel>(x => x.Name, "Email", 100);
        var model = new TestStringModel { Name = string.Empty };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorMessage("You must enter a Email");
    }

    [Fact]
    public void EmailRules_WhenInvalidFormat_HasValidationError()
    {
        var validator = new EmailRules<TestStringModel>(x => x.Name, "Email", 100);
        var model = new TestStringModel { Name = "not-an-email" };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorMessage("You must enter a valid Email");
    }

    [Fact]
    public void EmailRules_WhenTooLong_HasValidationError()
    {
        var validator = new EmailRules<TestStringModel>(x => x.Name, "Email", 10);
        var model = new TestStringModel { Name = "test@verylongdomain.com" };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorMessage("Email cannot be longer than 10 characters");
    }

    // F16: a caller limit above the Email value object's own limit is clamped to it. The format
    // check leaves an over-long address to the length rule, so without the clamp an address the
    // domain refuses passed validation.
    [Fact]
    public void EmailRules_CallerLimitAboveTheDomainLimit_IsClampedToIt()
    {
        var validator = new EmailRules<TestStringModel>(x => x.Name, "Email", EmailInvariants.MaxLength + 100);
        var tooLong = new string('a', EmailInvariants.MaxLength) + "@example.com";

        TestValidationResult<TestStringModel> result = validator.TestValidate(new TestStringModel { Name = tooLong });

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorMessage(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Email cannot be longer than {EmailInvariants.MaxLength} characters"));
        Email.Create(tooLong).IsFailure.Should().BeTrue("the validator now refuses exactly what the domain refuses");
    }

    [Fact]
    public void EmailRules_CallerLimitBelowTheDomainLimit_IsKept()
    {
        var validator = new EmailRules<TestStringModel>(x => x.Name, "Email", 20);

        TestValidationResult<TestStringModel> result = validator.TestValidate(new TestStringModel { Name = "someone.long@example.com" });

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorMessage("Email cannot be longer than 20 characters");
    }

    [Fact]
    public void EmailRules_WhenValid_NoErrors()
    {
        var validator = new EmailRules<TestStringModel>(x => x.Name, "Email", 100);
        var model = new TestStringModel { Name = "test@example.com" };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.Name);
    }

    // The server half of the email parity corpus. The UI's OptionalEmailAttributeTests runs the same
    // values through the client rule; a value moving between these two lists here must move there too.
    [Theory]
    [InlineData("user@example.com", true)]
    [InlineData("first.last+tag@sub.example.co.uk", true)]
    [InlineData("a@b", false)]
    [InlineData("plainaddress", false)]
    [InlineData("@example.com", false)]
    [InlineData("user@", false)]
    [InlineData("user@@example.com", false)]
    [InlineData("a@b@c", false)]
    [InlineData("@", false)]
    public void EmailRules_FormatVerdict_MatchesTheClientParityCorpus(string email, bool accepted)
    {
        var validator = new EmailRules<TestStringModel>(x => x.Name, "Email", 100);

        TestValidationResult<TestStringModel> result = validator.TestValidate(new TestStringModel { Name = email });

        if (accepted)
        {
            result.ShouldNotHaveValidationErrorFor(x => x.Name);
        }
        else
        {
            result.ShouldHaveValidationErrorFor(x => x.Name).WithErrorMessage("You must enter a valid Email");
        }
    }

    // ── PositiveIntRules ──
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void PositiveIntRules_WhenNotPositive_HasValidationError(int quantity)
    {
        var validator = new PositiveIntRules<TestIntModel>(x => x.Quantity, "Quantity");
        var model = new TestIntModel { Quantity = quantity };

        TestValidationResult<TestIntModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Quantity)
            .WithErrorMessage("Quantity must be a positive value");
    }

    [Fact]
    public void PositiveIntRules_WhenPositive_NoErrors()
    {
        var validator = new PositiveIntRules<TestIntModel>(x => x.Quantity, "Quantity");
        var model = new TestIntModel { Quantity = 5 };

        TestValidationResult<TestIntModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.Quantity);
    }

    // ── PositiveDecimalRules ──
    [Fact]
    public void PositiveDecimalRules_WhenZero_HasValidationError()
    {
        var validator = new PositiveDecimalRules<TestDecimalModel>(x => x.Price, "Price");
        var model = new TestDecimalModel { Price = 0m };

        TestValidationResult<TestDecimalModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Price)
            .WithErrorMessage("Price must be a positive value");
    }

    [Fact]
    public void PositiveDecimalRules_WhenPositive_NoErrors()
    {
        var validator = new PositiveDecimalRules<TestDecimalModel>(x => x.Price, "Price");
        var model = new TestDecimalModel { Price = 9.99m };

        TestValidationResult<TestDecimalModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.Price);
    }

    // ── NonNegativeIntRules ──
    [Fact]
    public void NonNegativeIntRules_WhenNegative_HasValidationError()
    {
        var validator = new NonNegativeIntRules<TestIntModel>(x => x.Quantity, "Stock");
        var model = new TestIntModel { Quantity = -1 };

        TestValidationResult<TestIntModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Quantity)
            .WithErrorMessage("Stock must be greater than or equal to 0");
    }

    [Fact]
    public void NonNegativeIntRules_WhenZero_NoErrors()
    {
        var validator = new NonNegativeIntRules<TestIntModel>(x => x.Quantity, "Stock");
        var model = new TestIntModel { Quantity = 0 };

        TestValidationResult<TestIntModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.Quantity);
    }

    // ── RequiredIdRules ──
    [Fact]
    public void RequiredIdRules_WhenIntIsZero_HasValidationError()
    {
        var validator = new RequiredIdRules<TestIntModel, int>(x => x.Quantity, "a Category");
        var model = new TestIntModel { Quantity = 0 };

        TestValidationResult<TestIntModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Quantity)
            .WithErrorMessage("You must specify a Category");
    }

    [Fact]
    public void RequiredIdRules_WhenIntIsPositive_NoErrors()
    {
        var validator = new RequiredIdRules<TestIntModel, int>(x => x.Quantity, "Category");
        var model = new TestIntModel { Quantity = 7 };

        TestValidationResult<TestIntModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.Quantity);
    }

    [Fact]
    public void RequiredIdRules_WhenGuidIsEmpty_HasValidationError()
    {
        var validator = new RequiredIdRules<TestGuidModel, Guid>(x => x.OwnerId, "an Owner");
        var model = new TestGuidModel { OwnerId = Guid.Empty };

        TestValidationResult<TestGuidModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.OwnerId)
            .WithErrorMessage("You must specify an Owner");
    }

    [Fact]
    public void RequiredIdRules_WhenGuidIsPopulated_NoErrors()
    {
        var validator = new RequiredIdRules<TestGuidModel, Guid>(x => x.OwnerId, "Owner");
        var model = new TestGuidModel { OwnerId = Guid.NewGuid() };

        TestValidationResult<TestGuidModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.OwnerId);
    }

    // ── OptionalPositiveIdRules ──
    [Fact]
    public void OptionalPositiveIdRules_WhenNull_NoErrors()
    {
        var validator = new OptionalPositiveIdRules<TestOptionalIntModel, int>(x => x.CategoryId, "Category ID");
        var model = new TestOptionalIntModel { CategoryId = null };

        TestValidationResult<TestOptionalIntModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.CategoryId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void OptionalPositiveIdRules_WhenNotPositive_HasValidationError(int categoryId)
    {
        var validator = new OptionalPositiveIdRules<TestOptionalIntModel, int>(x => x.CategoryId, "Category ID");
        var model = new TestOptionalIntModel { CategoryId = categoryId };

        TestValidationResult<TestOptionalIntModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.CategoryId)
            .WithErrorMessage("Category ID must be a valid positive value when provided.");
    }

    [Fact]
    public void OptionalPositiveIdRules_WhenPositive_NoErrors()
    {
        var validator = new OptionalPositiveIdRules<TestOptionalIntModel, int>(x => x.CategoryId, "Category ID");
        var model = new TestOptionalIntModel { CategoryId = 42 };

        TestValidationResult<TestOptionalIntModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.CategoryId);
    }

    // ── StrongPasswordRules ──
    [Fact]
    public void StrongPasswordRules_WhenEmpty_HasValidationError()
    {
        var validator = new StrongPasswordRules<TestStringModel>(x => x.Name);
        var model = new TestStringModel { Name = string.Empty };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorMessage("Password is required.");
    }

    [Fact]
    public void StrongPasswordRules_WhenTooShort_HasValidationError()
    {
        var validator = new StrongPasswordRules<TestStringModel>(x => x.Name);
        var model = new TestStringModel { Name = "Sh0rt!" };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorMessage("Password must be at least 8 characters.");
    }

    [Fact]
    public void StrongPasswordRules_WhenTooLong_HasValidationError()
    {
        var validator = new StrongPasswordRules<TestStringModel>(x => x.Name);
        var model = new TestStringModel { Name = "Aa1!" + new string('a', 125) };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorMessage("Password cannot be longer than 128 characters.");
    }

    // ── Code prefix: one rule set, one code per rule (G6-2) ──
    [Fact]
    public void StrongPasswordRules_WithCodePrefix_ShortPasswordYieldsPrefixedMinLength()
    {
        var validator = new StrongPasswordRules<TestStringModel>(x => x.Name, codePrefix: "Register.Password");

        var result = validator.TestValidate(new TestStringModel { Name = "Ab1!" });

        result.Errors.Select(e => e.ErrorCode).Should().Equal("Register.Password.MinLength");
    }

    // The exact codes Store's RegisterRequestValidator ships today, one per rule.
    [Theory]
    [InlineData("", "Register.Password.Required")]
    [InlineData("Ab1!", "Register.Password.MinLength")]
    [InlineData("lowercase1!", "Register.Password.Uppercase")]
    [InlineData("UPPERCASE1!", "Register.Password.Lowercase")]
    [InlineData("NoDigits!!", "Register.Password.Digit")]
    [InlineData("NoSpecial1", "Register.Password.SpecialCharacter")]
    public void StrongPasswordRules_WithCodePrefix_MatchesTheStoreRegisterCodes(string password, string expectedCode)
    {
        var validator = new StrongPasswordRules<TestStringModel>(x => x.Name, codePrefix: "Register.Password");

        var result = validator.TestValidate(new TestStringModel { Name = password });

        result.Errors.Select(e => e.ErrorCode).Should().Contain(expectedCode)
            .And.OnlyContain(code => code.StartsWith("Register.Password.", StringComparison.Ordinal));
    }

    [Fact]
    public void StrongPasswordRules_WithCodePrefix_TooLongYieldsPrefixedMaxLength()
    {
        var validator = new StrongPasswordRules<TestStringModel>(x => x.Name, codePrefix: "Register.Password");

        var result = validator.TestValidate(new TestStringModel { Name = "Aa1!" + new string('a', 125) });

        result.Errors.Select(e => e.ErrorCode).Should().Equal("Register.Password.MaxLength");
    }

    [Theory]
    [InlineData("", "Checkout.Shipping.City.Required")]
    [InlineData("A city name far too long", "Checkout.Shipping.City.MaxLength")]
    public void RequiredStringRules_WithCodePrefix_AppendsTheRuleName(string value, string expectedCode)
    {
        var validator = new RequiredStringRules<TestStringModel>(x => x.Name, "city", 10, codePrefix: "Checkout.Shipping.City");

        var result = validator.TestValidate(new TestStringModel { Name = value });

        result.Errors.Select(e => e.ErrorCode).Should().Equal(expectedCode);
    }

    [Theory]
    [InlineData("", "Register.Email.Required")]
    [InlineData("a@b", "Register.Email.Invalid")]
    [InlineData("averyveryverylong@example.com", "Register.Email.MaxLength")]
    public void EmailRules_WithCodePrefix_AppendsTheRuleName(string value, string expectedCode)
    {
        var validator = new EmailRules<TestStringModel>(x => x.Name, "Email", 20, codePrefix: "Register.Email");

        var result = validator.TestValidate(new TestStringModel { Name = value });

        result.Errors.Select(e => e.ErrorCode).Should().Equal(expectedCode);
    }

    [Theory]
    [InlineData("https://example.com/a-very-long-path/logo.png", "Sponsor.LogoUrl.MaxLength")]
    [InlineData("javascript:1", "Sponsor.LogoUrl.Invalid")]
    public void AbsoluteUrlRules_WithCodePrefix_AppendsTheRuleName(string value, string expectedCode)
    {
        var validator = new AbsoluteUrlRules<TestOptionalStringModel>(x => x.Description, "Logo URL", 20, codePrefix: "Sponsor.LogoUrl");

        var result = validator.TestValidate(new TestOptionalStringModel { Description = value });

        result.Errors.Select(e => e.ErrorCode).Should().Equal(expectedCode);
    }

    [Fact]
    public void Rules_WhenBothErrorCodeAndCodePrefixSupplied_Throw()
    {
        var act = () => new StrongPasswordRules<TestStringModel>(x => x.Name, "User.Password.Weak", "User.Password");

        act.Should().Throw<ArgumentException>();
    }

    // ── EmailRules agrees with the Email value object (G6-3) ──
    [Fact]
    public void EmailRules_AddressWithoutADotInTheDomain_FailsWithTheEmailValueObjectCode()
    {
        var voCode = Email.Create("a@b").Errors.Single().Code;
        var validator = new EmailRules<TestStringModel>(x => x.Name, "Email", 100);

        var result = validator.TestValidate(new TestStringModel { Name = "a@b" });

        result.Errors.Select(e => e.ErrorCode).Should().Equal(voCode);
    }

    [Fact]
    public void EmailRules_WellFormedAddress_Passes()
    {
        var validator = new EmailRules<TestStringModel>(x => x.Name, "Email", 100);

        validator.TestValidate(new TestStringModel { Name = "someone@example.com" }).IsValid.Should().BeTrue();
    }

    [Fact]
    public void EmailRules_EmptyValue_ReportsOnlyRequired()
    {
        var validator = new EmailRules<TestStringModel>(x => x.Name, "Email", 100);

        var result = validator.TestValidate(new TestStringModel { Name = string.Empty });

        result.Errors.Select(e => e.ErrorCode).Should().Equal("NotEmptyValidator");
    }
    [Theory]
    [InlineData("lowercase1!", "Password must contain at least one uppercase letter.")]
    [InlineData("UPPERCASE1!", "Password must contain at least one lowercase letter.")]
    [InlineData("NoDigits!!", "Password must contain at least one digit.")]
    [InlineData("NoSpecial1", "Password must contain at least one special character.")]
    public void StrongPasswordRules_WhenMissingACharacterClass_HasValidationError(string password, string expectedMessage)
    {
        var validator = new StrongPasswordRules<TestStringModel>(x => x.Name);
        var model = new TestStringModel { Name = password };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorMessage(expectedMessage);
    }

    [Fact]
    public void StrongPasswordRules_WhenAllCriteriaMet_NoErrors()
    {
        var validator = new StrongPasswordRules<TestStringModel>(x => x.Name);
        var model = new TestStringModel { Name = "Strong1!a" };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.Name);
    }

    // ── Optional errorCode: omitted leaves the existing behaviour untouched ──
    [Fact]
    public void RequiredStringRules_WhenErrorCodeOmitted_UsesFluentValidationDefaultCode()
    {
        var validator = new RequiredStringRules<TestStringModel>(x => x.Name, "Name", 50);
        var model = new TestStringModel { Name = string.Empty };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorCode("NotEmptyValidator");
    }

    [Fact]
    public void RequiredStringRules_WhenErrorCodeSupplied_AppliesItToTheNotEmptyRule()
    {
        var validator = new RequiredStringRules<TestStringModel>(x => x.Name, "Name", 50, "Question.QuestionText.Required");
        var model = new TestStringModel { Name = string.Empty };

        TestValidationResult<TestStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorCode("Question.QuestionText.Required")
            .WithErrorMessage("You must enter a Name");
    }

    // A supplied error code reaches the failing rule, whichever rule set and rule fails.
    [Theory]
    [InlineData("RequiredIdRules", "Session.EventId.Required")]
    [InlineData("OptionalPositiveIdRules", "Product.CategoryId.Invalid")]
    [InlineData("RequiredStringRules.MaxLength", "Question.QuestionText.Invalid")]
    [InlineData("OptionalStringRules", "Activity.VenueUrl.MaxLength")]
    [InlineData("EmailRules", "User.Email.Invalid")]
    [InlineData("PositiveDecimalRules", "Product.Price.NotPositive")]
    [InlineData("NonNegativeIntRules", "Activity.SortOrder.Negative")]
    [InlineData("StrongPasswordRules.EveryComplexityRule", "User.NewPassword.Weak")]
    [InlineData("AbsoluteUrlRules", "Sponsor.LogoUrl.Invalid")]
    public void Rules_WhenErrorCodeSupplied_AppliesIt(string rules, string errorCode)
    {
        var failure = rules switch
        {
            "RequiredIdRules" => new RequiredIdRules<TestIntModel, int>(x => x.Quantity, "Event", errorCode)
                .TestValidate(new TestIntModel { Quantity = 0 })
                .ShouldHaveValidationErrorFor(x => x.Quantity),
            "OptionalPositiveIdRules" => new OptionalPositiveIdRules<TestOptionalIntModel, int>(x => x.CategoryId, "Category ID", errorCode)
                .TestValidate(new TestOptionalIntModel { CategoryId = 0 })
                .ShouldHaveValidationErrorFor(x => x.CategoryId),
            "RequiredStringRules.MaxLength" => new RequiredStringRules<TestStringModel>(x => x.Name, "Name", 5, errorCode)
                .TestValidate(new TestStringModel { Name = "123456" })
                .ShouldHaveValidationErrorFor(x => x.Name),
            "OptionalStringRules" => new OptionalStringRules<TestOptionalStringModel>(x => x.Description, "Description", 5, errorCode)
                .TestValidate(new TestOptionalStringModel { Description = "123456" })
                .ShouldHaveValidationErrorFor(x => x.Description),
            "EmailRules" => new EmailRules<TestStringModel>(x => x.Name, "Email", 100, errorCode)
                .TestValidate(new TestStringModel { Name = "not-an-email" })
                .ShouldHaveValidationErrorFor(x => x.Name),
            "PositiveDecimalRules" => new PositiveDecimalRules<TestDecimalModel>(x => x.Price, "Price", errorCode)
                .TestValidate(new TestDecimalModel { Price = 0m })
                .ShouldHaveValidationErrorFor(x => x.Price),
            "NonNegativeIntRules" => new NonNegativeIntRules<TestIntModel>(x => x.Quantity, "Sort Order", errorCode)
                .TestValidate(new TestIntModel { Quantity = -1 })
                .ShouldHaveValidationErrorFor(x => x.Quantity),
            "StrongPasswordRules.EveryComplexityRule" => new StrongPasswordRules<TestStringModel>(x => x.Name, errorCode)
                .TestValidate(new TestStringModel { Name = "nospecial1" })
                .ShouldHaveValidationErrorFor(x => x.Name),
            "AbsoluteUrlRules" => new AbsoluteUrlRules<TestOptionalStringModel>(x => x.Description, "Logo URL", 200, errorCode)
                .TestValidate(new TestOptionalStringModel { Description = "javascript:alert(1)" })
                .ShouldHaveValidationErrorFor(x => x.Description),
            _ => throw new ArgumentOutOfRangeException(nameof(rules), rules, "Unknown rule set."),
        };

        failure.WithErrorCode(errorCode);
    }

    [Fact]
    public void PositiveIntRules_WhenErrorCodeSupplied_AppliesIt()
    {
        var validator = new PositiveIntRules<TestIntModel>(x => x.Quantity, "Sponsor ID", "CheckIn.SponsorId.Required");
        var model = new TestIntModel { Quantity = 0 };

        TestValidationResult<TestIntModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Quantity)
            .WithErrorCode("CheckIn.SponsorId.Required")
            .WithErrorMessage("Sponsor ID must be a positive value");
    }

    // ── AbsoluteUrlRules ──
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.com/logo.png")]
    [InlineData("http://example.com")]
    public void AbsoluteUrlRules_WhenAbsentOrAbsoluteHttp_NoErrors(string? url)
    {
        var validator = new AbsoluteUrlRules<TestOptionalStringModel>(x => x.Description, "Logo URL", 200);
        var model = new TestOptionalStringModel { Description = url };

        TestValidationResult<TestOptionalStringModel> result = validator.TestValidate(model);

        result.ShouldNotHaveValidationErrorFor(x => x.Description);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html;base64,PHNjcmlwdD4=")]
    [InlineData("/relative/path")]
    [InlineData("example.com")]
    public void AbsoluteUrlRules_WhenNotAbsoluteHttp_HasValidationError(string url)
    {
        var validator = new AbsoluteUrlRules<TestOptionalStringModel>(x => x.Description, "Logo URL", 200);
        var model = new TestOptionalStringModel { Description = url };

        TestValidationResult<TestOptionalStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Description)
            .WithErrorMessage("Logo URL must be an absolute http or https URL");
    }

    [Fact]
    public void AbsoluteUrlRules_WhenTooLong_HasValidationError()
    {
        var validator = new AbsoluteUrlRules<TestOptionalStringModel>(x => x.Description, "Logo URL", 20);
        var model = new TestOptionalStringModel { Description = "https://example.com/a-very-long-path/logo.png" };

        TestValidationResult<TestOptionalStringModel> result = validator.TestValidate(model);

        result.ShouldHaveValidationErrorFor(x => x.Description)
            .WithErrorMessage("Logo URL cannot be longer than 20 characters");
    }
}

// ── Test models ──
public sealed record TestStringModel
{
    public string Name { get; init; } = string.Empty;
}

public sealed record TestOptionalStringModel
{
    public string? Description { get; init; }
}

public sealed record TestIntModel
{
    public int Quantity { get; init; }
}

public sealed record TestDecimalModel
{
    public decimal Price { get; init; }
}

public sealed record TestOptionalIntModel
{
    public int? CategoryId { get; init; }
}

public sealed record TestGuidModel
{
    public Guid OwnerId { get; init; }
}
