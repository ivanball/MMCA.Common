using System.Globalization;
using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Http;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Components.Account;
using MMCA.Common.UI.Services.Account;
using MMCA.Common.UI.Services.Auth;
using MMCA.Common.UI.Services.Capabilities.Notifications;
using Moq;

namespace MMCA.Common.UI.Tests.Components.Account;

/// <summary>
/// The profile's "Delete my account" action: after the confirmation this device leaves the push list
/// while its token still works, the account is erased, the confirmation message is parked for the next
/// page, and the sign-out ends in one forced load of the home page.
/// </summary>
public sealed class DeleteMyAccountButtonTests : BunitTestBase
{
    private readonly List<string> _steps = [];
    private readonly Mock<IAccountUIService> _account = new();
    private readonly Mock<IAppDialogService> _dialogs = new();
    private readonly Mock<IAuthUIService> _auth = new();
    private readonly Mock<IPendingToastService> _pendingToast = new();
    private readonly Mock<IPushRegistrationService> _push = new();
    private readonly Mock<IToastService> _toast = new();

    public DeleteMyAccountButtonTests()
    {
        Confirms(true);
        Erases(Result.Success());
        _push.Setup(x => x.UnregisterAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Step("push off"));
        _push.Setup(x => x.RegisterAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Callback(() => _steps.Add("push on"));
        _pendingToast.Setup(x => x.QueueAsync(ToastSeverity.Success, "Account deleted successfully.", CancellationToken.None))
            .Callback(() => _steps.Add("message parked"));
        _auth.Setup(x => x.LogoutAsync()).Returns(() => Step("signed out"));

        Services.AddSingleton(_account.Object);
        Services.AddSingleton(_dialogs.Object);
        Services.AddSingleton(_auth.Object);
        Services.AddSingleton(_pendingToast.Object);
        Services.AddSingleton(_push.Object);
        Services.AddSingleton(_toast.Object);
    }

    [Fact]
    public async Task AConfirmedDelete_RunsItsStepsInOrder_AndLandsOnHomeOnce()
    {
        await ClickAsync();

        _steps.Should().Equal("push off", "erased", "message parked", "signed out");
        var landing = Services.GetRequiredService<BunitNavigationManager>().History.Should().ContainSingle().Which;
        landing.Uri.Should().Be("/");
        landing.Options.ForceLoad.Should().BeTrue();
        _toast.VerifyNoOtherCalls();
    }

    /// <summary>These answers say the server refused the request, so the account is still there.</summary>
    [Theory]
    [InlineData(400)]
    [InlineData(403)]
    [InlineData(409)]
    [InlineData(422)]
    [InlineData(429)]
    public async Task ARefusedDelete_PutsTheDeviceBackOnTheList_AndStaysSignedIn(int status)
    {
        Erases(Answered(status));

        var cut = await ClickAsync();

        _steps.Should().Equal("push off", "erased", "push on");
        _toast.Verify(x => x.Error("Failed to delete account."), Times.Once);
        Services.GetRequiredService<BunitNavigationManager>().History.Should().BeEmpty();
        cut.Find("button").HasAttribute("disabled").Should().BeFalse();
    }

    /// <summary>
    /// The request may have been carried out with its answer lost, and the delete is sent again on a lost
    /// answer: the second one then meets a refused token, a missing account or a server error. The person
    /// is told that the result is unknown, and a device of an erased account never returns to the list.
    /// </summary>
    [Theory]
    [InlineData("Http.Timeout")]
    [InlineData("Http.TransportFailure")]
    [InlineData("401")]
    [InlineData("404")]
    [InlineData("500")]
    [InlineData("502")]
    [InlineData("503")]
    [InlineData("504")]
    public async Task ADeleteWithAnUnknownOutcome_SaysSo_AndDoesNotPutTheDeviceBack(string answer)
    {
        Erases(Unknown(answer));

        var cut = await ClickAsync();

        Toasts().Should().Equal("We could not confirm whether your account was deleted. Sign in again to check.");
        _steps.Should().Equal("push off", "erased");
        Services.GetRequiredService<BunitNavigationManager>().History.Should().BeEmpty();
        cut.Find("button").HasAttribute("disabled").Should().BeFalse("the person can try again");
    }

    [Fact]
    public async Task ADeleteWithAnUnknownOutcome_SaysSo_InSpanish()
    {
        _dialogs.Setup(x => x.ConfirmAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), true))
            .ReturnsAsync(true);
        Erases(Unknown("Http.Timeout"));
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("es");
        try
        {
            var cut = RenderUnderTest<DeleteMyAccountButton>(p => p.Add(x => x.UserId, 42));
            await cut.Find("button").ClickAsync(new MouseEventArgs());

            Toasts().Should().Equal("No pudimos confirmar si su cuenta se eliminó. Inicie sesión de nuevo para comprobarlo.");
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task WithoutTheConfirmation_NothingHappens()
    {
        Confirms(false);

        await ClickAsync();

        _steps.Should().BeEmpty();
    }

    [Fact]
    public async Task AFailingPushStep_DoesNotStopTheDelete()
    {
        _push.Setup(x => x.UnregisterAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("no push"));

        await ClickAsync();

        _steps.Should().Equal("erased", "message parked", "signed out");
    }

    /// <summary>
    /// The server may have erased the account, so this device is not put back on the list: nothing would
    /// ever remove it again.
    /// </summary>
    [Fact]
    public async Task ADeleteWithNoAnswer_DoesNotPutTheDeviceBack()
    {
        _account.Setup(x => x.DeleteAsync(42, It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());

        await ClickAsync();

        _steps.Should().Equal("push off");
        _auth.Verify(x => x.LogoutAsync(), Times.Never);
    }

    private static Result Unknown(string answer) =>
        int.TryParse(answer, CultureInfo.InvariantCulture, out var status)
            ? Answered(status)
            : Result.Failure(Error.Unexpected(answer, "The request could not be completed."));

    private static Result Answered(int status) =>
        Result.Failure(ProblemDetailsResultReader.ParseProblemDetails(status, null));

    /// <summary>Every message shown, whatever its severity.</summary>
    private IEnumerable<string?> Toasts() => _toast.Invocations.Select(call => call.Arguments[0] as string);

    private async Task<IRenderedComponent<DeleteMyAccountButton>> ClickAsync()
    {
        var cut = RenderUnderTest<DeleteMyAccountButton>(p => p.Add(x => x.UserId, 42));
        cut.Find("button").TextContent.Should().Contain("Delete my account");
        await cut.Find("button").ClickAsync(new MouseEventArgs());
        return cut;
    }

    private Task Step(string name)
    {
        _steps.Add(name);
        return Task.CompletedTask;
    }

    private void Erases(Result answer) =>
        _account.Setup(x => x.DeleteAsync(42, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await Step("erased");
                return answer;
            });

    private void Confirms(bool answer) =>
        _dialogs.Setup(x => x.ConfirmAsync(
                "Confirm account deletion", It.IsAny<string>(), "Delete my account", "Cancel", true))
            .ReturnsAsync(answer);
}
