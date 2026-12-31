using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using MMCA.Common.Shared.ValueObjects.Contact;
using MMCA.Common.UI.Components.Forms;

namespace MMCA.Common.UI.Tests.Components.Forms;

/// <summary>
/// <see cref="UsStateSelect"/> and the search behind it (Store run 7 D1). The key presses themselves are
/// driven in a browser by <c>UsStateSelectTypingE2ETests</c>; here is what each typed text selects.
/// </summary>
public sealed class UsStateSelectTests : BunitTestBase
{
    [Fact]
    public void EveryRegion_IsFoundByItsWholeName_AndByItsCode_FromAnySelection()
    {
        foreach (var region in UsPostalRegions.All)
        {
            UsStateTypeAhead.Find(region.Name, currentCode: "TX").Should().Be(region.Code, region.Name);
            UsStateTypeAhead.Find(region.Code, currentCode: null).Should().Be(region.Code, region.Name);
        }
    }

    [Theory]
    [InlineData("t", null, "TN")]
    [InlineData("t", "TN", "TX")]
    [InlineData("t", "TX", "TN")]
    [InlineData("tt", "TN", "TX")]
    [InlineData("te", null, "TN")]
    [InlineData("tex", "TN", "TX")]
    [InlineData("ma", null, "MA")]
    [InlineData("mai", "MA", "ME")]
    [InlineData("new ", null, "NH")]
    [InlineData("new y", "NH", "NY")]
    [InlineData("zz", "TX", null)]
    [InlineData("texx", "TX", null)]
    [InlineData(" ", "TX", null)]
    public void PartOfAName_MovesTheSelection_OrLeavesItAlone(string typed, string? current, string? expected) =>
        UsStateTypeAhead.Find(typed, current).Should().Be(expected);

    [Fact]
    public async Task Typing_RaisesTheCode_AndTheFieldShowsTheName()
    {
        string? selected = null;
        var cut = RenderUnderTest<UsStateSelect>(p => p
            .Add(c => c.Label, "State")
            .Add(c => c.ValueChanged, EventCallback.Factory.Create<string?>(this, value => selected = value)));

        await cut.Instance.OnTypedAsync("Texas");
        selected.Should().Be("TX");

        cut.Render(p => p.Add(c => c.Value, selected));
        cut.Find("input").GetAttribute("value").Should().Be("Texas");
    }

    [Fact]
    public async Task TypingTheSelectedState_OrWhileDisabled_RaisesNothing()
    {
        var raised = 0;
        var cut = RenderUnderTest<UsStateSelect>(p => p
            .Add(c => c.Value, "TX")
            .Add(c => c.ValueChanged, EventCallback.Factory.Create<string?>(this, _ => raised++)));

        await cut.Instance.OnTypedAsync("Texas");
        cut.Render(p => p.Add(c => c.Disabled, true));
        await cut.Instance.OnTypedAsync("Ohio");

        raised.Should().Be(0);
    }
}
