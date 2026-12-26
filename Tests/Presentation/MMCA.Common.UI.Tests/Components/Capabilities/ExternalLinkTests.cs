using AngleSharp.Dom;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.UI.Components.Capabilities;
using MMCA.Common.UI.Services.Capabilities.Interop;
using MudBlazor;

namespace MMCA.Common.UI.Tests.Components.Capabilities;

/// <summary>
/// Covers <see cref="ExternalLink"/> (ADR-042): web heads keep a real new-tab anchor, while
/// an intercepting host (BlazorWebView) routes the click through
/// <see cref="IExternalLinkService.OpenAsync"/> because <c>target="_blank"</c> dead-ends there.
/// </summary>
public sealed class ExternalLinkTests : BunitTestBase
{
    [Fact]
    public void OnWebHosts_RendersPlainNewTabAnchor()
    {
        Services.AddSingleton<IExternalLinkService, NullExternalLinkService>();

        var cut = RenderUnderTest<ExternalLink>(p => p
            .Add(c => c.Href, "https://example.com/talk")
            .AddChildContent("Watch live"));

        var anchor = cut.Find("a");
        anchor.GetAttribute("href").Should().Be("https://example.com/talk");
        anchor.GetAttribute("target").Should().Be("_blank");
        anchor.GetAttribute("rel").Should().Contain("noopener");
        cut.Markup.Should().Contain("Watch live");
    }

    [Fact]
    public async Task OnInterceptingHosts_ClickOpensThroughTheService()
    {
        var fake = new FakeExternalLinkService();
        Services.AddSingleton<IExternalLinkService>(fake);

        var cut = RenderUnderTest<ExternalLink>(p => p
            .Add(c => c.Href, "https://example.com/talk")
            .AddChildContent("Watch live"));

        await cut.Find("a").ClickAsync(new MouseEventArgs());

        fake.Opened.Should().ContainSingle().Which.Should().Be(new Uri("https://example.com/talk"));
    }

    [Fact]
    public async Task OnInterceptingHosts_InvalidHrefIsIgnored()
    {
        var fake = new FakeExternalLinkService();
        Services.AddSingleton<IExternalLinkService>(fake);

        var cut = RenderUnderTest<ExternalLink>(p => p
            .Add(c => c.Href, "not-an-absolute-url")
            .AddChildContent("Broken"));

        await cut.Find("a").ClickAsync(new MouseEventArgs());

        fake.Opened.Should().BeEmpty();
    }

    /// <summary>G26-5: a stored script or app-scheme target renders as plain text, never as a link.</summary>
    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("intent://scan/#Intent;scheme=zxing;end")]
    public void OnWebHosts_ADisallowedScheme_RendersPlainText(string href)
    {
        Services.AddSingleton<IExternalLinkService, NullExternalLinkService>();

        var cut = RenderUnderTest<ExternalLink>(p => p
            .Add(c => c.Href, href)
            .Add(c => c.Class, "session-live-stream")
            .AddChildContent("Watch live"));

        cut.FindAll("a").Should().BeEmpty();
        cut.Find("span.session-live-stream").TextContent.Should().Be("Watch live");
        cut.Markup.Should().NotContain(href);
    }

    [Fact]
    public void OnInterceptingHosts_ADisallowedScheme_RendersNothingToClick()
    {
        var fake = new FakeExternalLinkService();
        Services.AddSingleton<IExternalLinkService>(fake);

        var cut = RenderUnderTest<ExternalLink>(p => p
            .Add(c => c.Href, "file:///data/data/app/secrets.db")
            .AddChildContent("Open"));

        cut.FindAll("a").Should().BeEmpty();
        fake.Opened.Should().BeEmpty();
    }

    [Theory]
    [InlineData("mailto:support@example.com")]
    [InlineData("tel:+14045550100")]
    [InlineData("otpauth://totp/MMCA:user@example.com?secret=ABC&issuer=MMCA")]
    public void OnWebHosts_ContactAndAuthenticatorSchemes_StayLinks(string href)
    {
        Services.AddSingleton<IExternalLinkService, NullExternalLinkService>();

        var cut = RenderUnderTest<ExternalLink>(p => p
            .Add(c => c.Href, href)
            .AddChildContent("Contact"));

        cut.Find("a").GetAttribute("href").Should().Be(href);
    }

    // == Attributes of the page's own ==
    // A logo link has no text, so its name is its aria-label; a test finds a link by its data-testid.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ALink_CarriesThePagesOwnAttributes_AndStillOpensOutside(bool intercepts)
    {
        var opened = UseHost(intercepts);

        var cut = RenderMarkup(
            ("Href", "https://example.com/sponsor"),
            ("aria-label", "Visit Contoso"),
            ("data-testid", "sponsor-link"));

        var anchor = cut.Find("a[data-testid=sponsor-link]");
        anchor.GetAttribute("aria-label").Should().Be("Visit Contoso");
        return AssertOpensOutsideAsync(anchor, "https://example.com/sponsor", opened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThePagesOwnAttributes_NeverChangeHowTheLinkOpens(bool asButton)
    {
        UseHost(intercepts: false);

        var cut = RenderMarkup(
            [
                ("Href", "https://example.com/sponsor"),
                ("target", "_self"),
                ("rel", "opener"),
                .. asButton ? ButtonLook : [],
            ]);

        cut.Find("a").GetAttribute("target").Should().Be("_blank");
        cut.Find("a").GetAttribute("rel").Should().Be("noopener noreferrer");
    }

    // == The button form ==
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WithAVariant_ItLooksLikeAButton_AndOpensOutside(bool intercepts)
    {
        var opened = UseHost(intercepts);

        var cut = RenderMarkup(
            [
                ("Href", "https://example.com/tickets"),
                ("Class", "sponsor-cta-btn"),
                ("aria-label", "Get tickets for the conference"),
                ("data-testid", "tickets"),
                .. ButtonLook,
            ]);

        var anchor = cut.Find("a[data-testid=tickets]");
        anchor.ClassList.Should().Contain(
            ["mud-button-root", "mud-button-filled", "mud-button-filled-secondary", "mud-button-filled-size-large", "sponsor-cta-btn"]);
        anchor.QuerySelectorAll(".mud-button-icon-start svg").Should().ContainSingle();
        anchor.TextContent.Trim().Should().Be("Open");
        anchor.GetAttribute("aria-label").Should().Be("Get tickets for the conference");
        return AssertOpensOutsideAsync(anchor, "https://example.com/tickets", opened);
    }

    [Theory]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("intent://scan/#Intent;scheme=zxing;end", true)]
    public void WithAVariant_ADisallowedScheme_RendersNothingToClick(string href, bool intercepts)
    {
        UseHost(intercepts);

        var cut = RenderMarkup([("Href", href), ("data-testid", "tickets"), .. ButtonLook]);

        cut.FindAll("a, button").Should().BeEmpty();
        cut.Markup.Should().Contain("Open").And.NotContain(href);
    }

    // == One click, one page ==
    // The web view follows the anchor on its own, so a host that opens the link itself has to cancel that.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnInterceptingHosts_OneClick_OpensThroughTheServiceOnly(bool asButton)
    {
        var opened = UseHost(intercepts: true);

        var cut = RenderMarkup(
            [
                ("Href", "https://example.com/sponsor"),
                ("aria-label", "Visit Contoso"),
                ("data-testid", "sponsor-link"),
                .. asButton ? ButtonLook : [],
            ]);

        var anchor = cut.Find("a[data-testid=sponsor-link]");
        var browserAlsoFollows = !IsDefaultActionPrevented(anchor);
        anchor.GetAttribute("aria-label").Should().Be("Visit Contoso");
        await AssertOpensOutsideAsync(anchor, "https://example.com/sponsor", opened);
        browserAlsoFollows.Should().BeFalse("the service already opened the page, so the browser must not open it again");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnWebHosts_TheBrowserFollowsTheLink(bool asButton)
    {
        var opened = UseHost(intercepts: false);

        var cut = RenderMarkup(
            [
                ("Href", "https://example.com/sponsor"),
                ("aria-label", "Visit Contoso"),
                ("data-testid", "sponsor-link"),
                .. asButton ? ButtonLook : [],
            ]);

        var anchor = cut.Find("a[data-testid=sponsor-link]");
        anchor.GetAttribute("aria-label").Should().Be("Visit Contoso");
        await AssertOpensOutsideAsync(anchor, "https://example.com/sponsor", opened);
        IsDefaultActionPrevented(anchor).Should().BeFalse("nothing else opens the page on the web");
    }

    /// <summary>
    /// Follows a click up from the anchor as Blazor does: each element may cancel the default action, and
    /// an element that stops propagation hides the click from everything above it.
    /// </summary>
    private static bool IsDefaultActionPrevented(IElement anchor)
    {
        for (var element = anchor; element is not null; element = element.ParentElement)
        {
            if (element.HasAttribute("blazor:onclick:preventdefault"))
            {
                return true;
            }

            if (element.HasAttribute("blazor:onclick:stoppropagation"))
            {
                return false;
            }
        }

        return false;
    }

    private static (string Name, object Value)[] ButtonLook =>
        [("Variant", Variant.Filled), ("Color", Color.Secondary), ("Size", Size.Large), ("StartIcon", Icons.Material.Filled.ConfirmationNumber)];

    private static async Task AssertOpensOutsideAsync(IElement anchor, string href, List<Uri>? opened)
    {
        anchor.GetAttribute("href").Should().Be(href);
        anchor.GetAttribute("target").Should().Be("_blank");
        anchor.GetAttribute("rel").Should().Be("noopener noreferrer");
        if (opened is not null)
        {
            await anchor.ClickAsync(new MouseEventArgs());
            opened.Should().Equal(new Uri(href));
        }
    }

    /// <summary>Registers a web host, or a host that opens links itself and records them.</summary>
    private List<Uri>? UseHost(bool intercepts)
    {
        if (!intercepts)
        {
            Services.AddSingleton<IExternalLinkService, NullExternalLinkService>();
            return null;
        }

        var fake = new FakeExternalLinkService();
        Services.AddSingleton<IExternalLinkService>(fake);
        return fake.Opened;
    }

    /// <summary>Renders the component as a page's markup does: by attribute name.</summary>
    private IRenderedComponent<IComponent> RenderMarkup(params (string Name, object Value)[] attributes) =>
        Render(builder =>
        {
            builder.OpenComponent<ExternalLink>(0);
            foreach (var (name, value) in attributes)
            {
                builder.AddComponentParameter(1, name, value);
            }

            builder.AddAttribute(2, nameof(ExternalLink.ChildContent), (RenderFragment)(content => content.AddContent(0, "Open")));
            builder.CloseComponent();
        });

    private sealed class FakeExternalLinkService : IExternalLinkService
    {
        public List<Uri> Opened { get; } = [];

        public bool InterceptsLinks => true;

        public Task<bool> OpenAsync(Uri uri, CancellationToken cancellationToken = default)
        {
            Opened.Add(uri);
            return Task.FromResult(true);
        }
    }
}
