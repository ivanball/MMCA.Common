using AwesomeAssertions;
using FluentValidation.TestHelper;
using MMCA.Common.Application.Validation;

namespace MMCA.Common.Application.Tests.Validation;

/// <summary>
/// <see cref="AbsoluteUrlRules{T}"/> and text of spaces only: the request validator passes what the
/// form rule passes, and still refuses a bad address that has spaces around it.
/// </summary>
public sealed class AbsoluteUrlRulesBlankTests
{
    private readonly AbsoluteUrlRules<TestOptionalStringModel> _sut =
        new(x => x.Description, "Logo URL", 200, codePrefix: "Sponsor.LogoUrl");

    [Theory]
    [InlineData(" ")]
    [InlineData("     ")]
    [InlineData("\t")]
    [InlineData(" \r\n ")]
    public void TextOfSpacesOnly_CountsAsAbsent(string url) =>
        _sut.TestValidate(new TestOptionalStringModel { Description = url })
            .ShouldNotHaveAnyValidationErrors();

    [Theory]
    [InlineData(" javascript:alert(1)")]
    [InlineData("  javascript:alert(1)  ")]
    [InlineData(" data:text/html;base64,PHNjcmlwdD4= ")]
    [InlineData(" images/logo.png ")]
    [InlineData(" /images/logo.png ")]
    [InlineData(" example.com ")]
    public void ARefusedAddress_StaysRefusedWithSpacesAroundIt(string url) =>
        _sut.TestValidate(new TestOptionalStringModel { Description = url })
            .Errors.Select(e => e.ErrorCode).Should().Equal("Sponsor.LogoUrl.Invalid");
}
