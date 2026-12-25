using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Pages.Auth;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Capabilities;
using Moq;

namespace MMCA.Common.UI.Tests.Pages.Auth.EmailConfirmation;

/// <summary>
/// The first load of <c>/confirm-email</c> from a link that carries its address and single-use token in
/// the QUERY STRING: both leave the address bar and the history entry before the token is sent, so a
/// request that is slow or refused never shows it. Other parameters stay, and a fragment that was read
/// is not put back.
/// </summary>
public sealed class ConfirmEmailFirstQueryLinkTests : BunitTestBase
{
    private readonly Mock<IEmailConfirmationUIService> _confirmation = new();
    private readonly List<string> _addressWhenRedeemed = [];
    private Result _answer = Result.Success();

    public ConfirmEmailFirstQueryLinkTests()
    {
        Services.AddSingleton(_confirmation.Object);
        _confirmation
            .Setup(x => x.ConfirmEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => _addressWhenRedeemed.Add(Navigation.Uri))
            .ReturnsAsync(() => _answer);
    }

    private BunitNavigationManager Navigation => Services.GetRequiredService<BunitNavigationManager>();

    [Fact]
    public async Task TheLinkLeavesTheAddressBar_BeforeItIsRedeemedOnce()
    {
        var cut = RenderPage("/confirm-email?email=grace%40example.com&token=tok-1&lang=en");

        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-success]"));
        _confirmation.Verify(x => x.ConfirmEmailAsync("grace@example.com", "tok-1", It.IsAny<CancellationToken>()), Times.Once());
        _addressWhenRedeemed.Should().ContainSingle().Which.Should().EndWith("/confirm-email?lang=en");
        Navigation.Uri.Should().EndWith("/confirm-email?lang=en", "only the link's own parameters are taken out");
        Navigation.History.Should().NotContain(entry => entry.Uri.Contains("tok-1", StringComparison.Ordinal), "Back must not bring the token back");
    }

    [Fact]
    public async Task ARefusedLink_KeepsItsValuesInTheForm_AndNotInTheAddressBar()
    {
        _answer = Result.Failure(Error.Unauthorized("Authentication.InvalidConfirmationToken", "Invalid token."));

        var cut = RenderPage("/confirm-email?email=grace%40example.com&token=tok-1");

        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-error]"));
        cut.Find("input[data-testid=confirm-email-address]").GetAttribute("value").Should().Be("grace@example.com");
        cut.Find("input[data-testid=confirm-email-token]").GetAttribute("value").Should().Be("tok-1");
        Navigation.Uri.Should().EndWith("/confirm-email");
    }

    [Fact]
    public async Task ALinkWithOnlyTheToken_LeavesTheAddressBar_WithoutBeingRedeemed()
    {
        var cut = RenderPage("/confirm-email?token=tok-1");

        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-submit]"));
        cut.Find("input[data-testid=confirm-email-token]").GetAttribute("value").Should().Be("tok-1");
        _addressWhenRedeemed.Should().BeEmpty();
        Navigation.Uri.Should().EndWith("/confirm-email");
    }

    // Reading the fragment takes it out of the browser's address bar, which the navigation manager does
    // not see: a scrub built on its address would put the token back.
    [Fact]
    public async Task ALinkSplitOverTheQueryAndTheFragment_LeavesNeitherInTheAddressBar()
    {
        var addressWhenRead = new List<string>();
        Services.AddScoped<CapabilitiesJsModule>();
        JSInterop.SetupModule("./_content/MMCA.Common.UI/capabilities-interop.js")
            .Setup<string?>("locationHashTake", _ =>
            {
                addressWhenRead.Add(Navigation.Uri);
                return true;
            })
            .SetResult("token=tok-1");

        var cut = RenderPage("/confirm-email?email=grace%40example.com&lang=en#token=tok-1");

        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-success]"));
        _confirmation.Verify(x => x.ConfirmEmailAsync("grace@example.com", "tok-1", It.IsAny<CancellationToken>()), Times.Once());
        addressWhenRead.Should().NotBeEmpty().And.OnlyContain(uri => uri.EndsWith("#token=tok-1"), "a scrub before the read would lose the fragment");
        _addressWhenRedeemed.Should().ContainSingle().Which.Should().EndWith("/confirm-email?lang=en");
        Navigation.Uri.Should().EndWith("/confirm-email?lang=en");
    }

    // Control: without a link there is nothing to take out.
    [Fact]
    public async Task WithoutALink_TheAddressIsNotTouched()
    {
        var cut = RenderPage("/confirm-email?lang=en");

        await cut.WaitForAssertionAsync(() => cut.Find("[data-testid=confirm-email-submit]"));
        Navigation.History.Should().ContainSingle("the page itself navigated nowhere").Which.Uri.Should().Be("/confirm-email?lang=en");
    }

    private IRenderedComponent<ConfirmEmail> RenderPage(string relativeUri)
    {
        RenderMudProviders();
        Navigation.NavigateTo(relativeUri);
        return RenderUnderTest<ConfirmEmail>(_ => { });
    }
}
