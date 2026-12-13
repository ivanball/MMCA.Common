using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Components.Auth;
using MMCA.Common.UI.Services.Auth;
using Moq;

namespace MMCA.Common.UI.Tests.Components.Auth;

/// <summary>
/// D9 (Run 15): the card's ErrorSummary reads <c>MudForm.Errors</c>, but the form re-validating a
/// field does not re-render the card, so after a wrong current password the summary kept "Current
/// password is incorrect." once the user edited the field and its own message had cleared. The card
/// now re-renders when the form's errors change, so the summary follows the field.
/// </summary>
/// <remarks>
/// MudForm re-renders on its own after a field change, so an element found outside the renderer can
/// carry a retired event handler id by the time the event is dispatched. Each find-and-dispatch runs
/// inside one <c>cut.InvokeAsync</c>, as in <see cref="ChangePasswordCardTests"/>.
/// </remarks>
public sealed class ChangePasswordCardErrorSummaryTests : BunitTestBase
{
    private const string Refusal = "The current password is incorrect.";

    private readonly Mock<IAuthUIService> _auth = new();

    public ChangePasswordCardErrorSummaryTests()
    {
        Services.AddSingleton(_auth.Object);
        Services.AddSingleton(Mock.Of<IToastService>());
    }

    [Fact]
    public async Task WrongCurrentPassword_ThenEditingTheField_ClearsTheSummary()
    {
        _auth.Setup(a => a.ChangePasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Failure(Error.Validation("Auth.InvalidCurrentPassword", Refusal)));
        var cut = RenderUnderTest<ChangePasswordCard>(_ => { });

        await ChangeAsync(cut, 0, "Wrong-1");
        await ChangeAsync(cut, 1, "New-Password-1");
        await ChangeAsync(cut, 2, "New-Password-1");
        await cut.InvokeAsync(() => cut.Find(".mud-card-actions button").ClickAsync(new MouseEventArgs()));
        await cut.WaitForAssertionAsync(() => Summary(cut).Should().Contain(Refusal));

        await ChangeAsync(cut, 0, "Right-1");

        await cut.WaitForAssertionAsync(() => Summary(cut).Should().NotContain(Refusal));
    }

    // The ErrorSummary is the only role="alert" block the card renders; empty when it rendered nothing.
    private static string Summary(IRenderedComponent<ChangePasswordCard> cut) =>
        string.Concat(cut.FindAll("[role=alert]").Select(alert => alert.TextContent));

    private static Task ChangeAsync(IRenderedComponent<ChangePasswordCard> cut, int field, string value) =>
        cut.InvokeAsync(() => cut.FindAll("input[type=password]")[field].ChangeAsync(new ChangeEventArgs { Value = value }));
}
