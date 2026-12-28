using AwesomeAssertions;
using MMCA.Common.Domain.Invariants;
using MMCA.Common.Shared.Abstractions;

namespace MMCA.Common.Domain.Tests.Invariants;

/// <summary>
/// The two URL invariants and text of spaces only: it counts as an absent optional field, as the form
/// rule <c>AbsoluteUrlAttribute</c> counts it, while a refused address stays refused however many
/// spaces stand around it.
/// </summary>
public sealed class CommonInvariantsBlankUrlTests
{
    public static TheoryData<string> BlankTexts => [" ", "     ", "\t", " \r\n "];

    public static TheoryData<string> AddressesBothRulesRefuse =>
    [
        "javascript:alert(1)",
        " javascript:alert(1)",
        "  javascript:alert(1)  ",
        "\tjavascript:alert(1)",
        "data:text/html;base64,PHNjcmlwdD4=",
        " data:text/html;base64,PHNjcmlwdD4= ",
        "images/logo.png",
        " images/logo.png ",
        "/images/logo.png",
        " /images/logo.png ",
        " example.com ",
    ];

    [Theory]
    [MemberData(nameof(BlankTexts))]
    public void EnsureUrlIsWellFormed_TextOfSpacesOnly_CountsAsAbsent(string url) =>
        WellFormed(url).IsSuccess.Should().BeTrue();

    [Theory]
    [MemberData(nameof(BlankTexts))]
    public void EnsureUrlIsAbsoluteHttps_TextOfSpacesOnly_CountsAsAbsent(string url) =>
        AbsoluteHttps(url).IsSuccess.Should().BeTrue();

    [Theory]
    [MemberData(nameof(AddressesBothRulesRefuse))]
    public void EnsureUrlIsWellFormed_ARefusedAddress_StaysRefusedWithSpacesAroundIt(string url) =>
        AssertRefused(WellFormed(url));

    [Theory]
    [MemberData(nameof(AddressesBothRulesRefuse))]
    [InlineData("http://example.com/logo.png")]
    [InlineData(" http://example.com/logo.png ")]
    public void EnsureUrlIsAbsoluteHttps_ARefusedAddress_StaysRefusedWithSpacesAroundIt(string url) =>
        AssertRefused(AbsoluteHttps(url));

    private static Result WellFormed(string url) =>
        CommonInvariants.EnsureUrlIsWellFormed(url, "Sponsor.LogoUrl.Invalid", "Message", "Create", "logoUrl");

    private static Result AbsoluteHttps(string url) =>
        CommonInvariants.EnsureUrlIsAbsoluteHttps(url, "Sponsor.LogoUrl.Invalid", "Message", "Create", "logoUrl");

    private static void AssertRefused(Result result)
    {
        result.IsFailure.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be("Sponsor.LogoUrl.Invalid");
        error.Type.Should().Be(ErrorType.Invariant);
        error.Target.Should().Be("logoUrl");
    }
}
