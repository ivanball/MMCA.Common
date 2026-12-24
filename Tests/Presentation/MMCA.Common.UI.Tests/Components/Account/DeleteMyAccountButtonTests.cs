using AwesomeAssertions;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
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

    [Fact]
    public async Task ARefusedDelete_PutsTheDeviceBackOnTheList_AndStaysSignedIn()
    {
        Erases(Result.Failure(Error.Unexpected("Http.TransportFailure", "The request could not be completed.")));

        var cut = await ClickAsync();

        _steps.Should().Equal("push off", "erased", "push on");
        _toast.Verify(x => x.Error("Failed to delete account."), Times.Once);
        Services.GetRequiredService<BunitNavigationManager>().History.Should().BeEmpty();
        cut.Find("button").HasAttribute("disabled").Should().BeFalse();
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
