using System.Globalization;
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
/// The shared change-password section both consumers' profile pages render: client-side validation
/// (required, min-length, complexity, match) stops an invalid submit before any server call, a valid submit calls
/// <see cref="IAuthUIService.ChangePasswordAsync"/>, and the outcome is toasted in the component's own
/// localized text and reported through <c>OnChanged</c> / <c>OnFailed</c>.
/// </summary>
public sealed class ChangePasswordCardTests : BunitTestBase
{
    private readonly Mock<IAuthUIService> _auth = new();
    private readonly Mock<IToastService> _toast = new();

    public ChangePasswordCardTests()
    {
        Services.AddSingleton(_auth.Object);
        Services.AddSingleton(_toast.Object);
    }

    [Fact]
    public void Renders_ThreePasswordFields_AndTheHelperTextForTheMinimum()
    {
        var cut = RenderUnderTest<ChangePasswordCard>(_ => { });

        cut.FindAll("input[type=password]").Should().HaveCount(3);
        cut.Markup.Should().Contain("Minimum 8 characters");
        SubmitButton(cut).TextContent.Should().Contain("Change Password");
    }

    [Fact]
    public void MinLengthParameter_DrivesTheHelperText()
    {
        var cut = RenderUnderTest<ChangePasswordCard>(p => p.Add(c => c.MinLength, 12));

        cut.Markup.Should().Contain("Minimum 12 characters");
    }

    [Fact]
    public async Task EmptySubmit_ShowsTheRequiredMessages_AndCallsNoService()
    {
        var cut = RenderUnderTest<ChangePasswordCard>(_ => { });

        await SubmitAsync(cut);

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Current password is required."));
        _auth.Verify(a => a.ChangePasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ShortNewPassword_IsRejectedClientSide()
    {
        var cut = RenderUnderTest<ChangePasswordCard>(_ => { });

        await FillAsync(cut, "Current-1", "short", "short");
        await SubmitAsync(cut);

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("New password must be at least 8 characters."));
        _auth.Verify(a => a.ChangePasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MismatchedConfirmation_IsRejectedClientSide()
    {
        var cut = RenderUnderTest<ChangePasswordCard>(_ => { });

        await FillAsync(cut, "Current-1", "New-Password-1", "New-Password-2");
        await SubmitAsync(cut);

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("New passwords do not match."));
        _auth.Verify(a => a.ChangePasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ValidSubmit_ChangesThePassword_ToastsSuccess_AndRaisesOnChanged()
    {
        _auth.Setup(a => a.ChangePasswordAsync("Current-1", "New-Password-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Success());
        var changed = false;
        var cut = RenderUnderTest<ChangePasswordCard>(p => p.Add(c => c.OnChanged, () => changed = true));

        await FillAsync(cut, "Current-1", "New-Password-1", "New-Password-1");
        await SubmitAsync(cut);

        await cut.WaitForAssertionAsync(() => changed.Should().BeTrue());
        _toast.Verify(t => t.Success("Password changed successfully."), Times.Once);
        _toast.Verify(t => t.Error(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task RefusedChange_ToastsTheServersReason_AndRaisesOnFailedWithTheResult()
    {
        var refusal = Result.Failure(Error.Validation("Auth.InvalidCurrentPassword", "The current password is incorrect."));
        _auth.Setup(a => a.ChangePasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(refusal);
        Result? reported = null;
        var cut = RenderUnderTest<ChangePasswordCard>(p => p.Add(c => c.OnFailed, r => reported = r));

        await FillAsync(cut, "Wrong-1", "New-Password-1", "New-Password-1");
        await SubmitAsync(cut);

        await cut.WaitForAssertionAsync(() => reported.Should().BeSameAs(refusal));
        _toast.Verify(t => t.Error("The current password is incorrect."), Times.Once);
        _toast.Verify(t => t.Error(It.IsAny<string>()), Times.Once);
        _toast.Verify(t => t.Success(It.IsAny<string>()), Times.Never);
    }

    // M235: a second click that lands before the disabled render reaches the button must not submit
    // the same change again (it would send the now-stale current password and count a failed attempt).
    // Both submits are dispatched back to back with no render between them, which is exactly the
    // window the Disabled binding cannot close.
    [Fact]
    public async Task DoubleSubmit_BeforeTheDisabledRender_CallsTheServiceOnce()
    {
        var pending = new TaskCompletionSource<Result>();
        _auth.Setup(a => a.ChangePasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderUnderTest<ChangePasswordCard>(_ => { });
        await FillAsync(cut, "Current-1", "New-Password-1", "New-Password-1");
        var save = typeof(ChangePasswordCard).GetMethod("SavePasswordAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        Task first = Task.CompletedTask;
        Task second = Task.CompletedTask;
        await cut.InvokeAsync(() =>
        {
            first = (Task)save.Invoke(cut.Instance, null)!;
            second = (Task)save.Invoke(cut.Instance, null)!;
        });
        pending.SetResult(Result.Success());
        await cut.InvokeAsync(() => Task.WhenAll(first, second));

        _auth.Verify(a => a.ChangePasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _toast.Verify(t => t.Success("Password changed successfully."), Times.Once);
    }

    [Fact]
    public void MaxLength_WhenSet_BoundsTheNewPasswordInput()
    {
        var cut = RenderUnderTest<ChangePasswordCard>(p => p.Add(c => c.MaxLength, 128));

        cut.FindAll("input[type=password]")[1].GetAttribute("maxlength").Should().Be("128");
    }

    [Fact]
    public async Task NewPasswordFailingComplexity_ShowsTheComplexityMessageUnderTheNewPasswordField_AndCallsNoService()
    {
        var cut = RenderUnderTest<ChangePasswordCard>(_ => { });

        // Long enough for MinLength, but no uppercase letter and no special character.
        await FillAsync(cut, "Current-1", "alllowercase1", "alllowercase1");
        await SubmitAsync(cut);

        await cut.WaitForAssertionAsync(() => NewPasswordField(cut).TextContent.Should().Contain(
            "Password must be at least 8 characters and include uppercase, lowercase, a digit, and a special character."));
        _auth.Verify(a => a.ChangePasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void MaxLength_ByDefault_BoundsTheNewPasswordInputToTheServerMaximum()
    {
        var cut = RenderUnderTest<ChangePasswordCard>(_ => { });

        cut.FindAll("input[type=password]")[1].GetAttribute("maxlength").Should().Be("128");
    }

    [Fact]
    public async Task RefusalTargetedAtTheNewPassword_ShowsTheServersMessageUnderTheNewPasswordField()
    {
        const string message = "This password has appeared in a known data breach.";
        var refusal = Result.Failure(Error.Validation("Password.Breached", message, target: "Request.NewPassword"));
        _auth.Setup(a => a.ChangePasswordAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(refusal);
        var cut = RenderUnderTest<ChangePasswordCard>(_ => { });

        await FillAsync(cut, "Current-1", "New-Password-1", "New-Password-1");
        await SubmitAsync(cut);

        await cut.WaitForAssertionAsync(() => NewPasswordField(cut).TextContent.Should().Contain(message));
        _toast.Verify(t => t.Error(message), Times.Once);
    }

    [Fact]
    public void AdditionalActions_RenderAfterTheSubmitButton()
    {
        var cut = RenderUnderTest<ChangePasswordCard>(p => p.Add(
            c => c.AdditionalActions,
            b => b.AddMarkupContent(0, "<a id=\"manage-devices\">Manage devices</a>")));

        cut.Find("#manage-devices").TextContent.Should().Be("Manage devices");
    }

    [Fact]
    public void InSpanish_RendersTheSpanishLabels()
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("es-ES");
        try
        {
            var cut = RenderUnderTest<ChangePasswordCard>(_ => { });

            cut.Markup.Should().Contain("Contraseña actual");
            cut.Markup.Should().Contain("Mínimo 8 caracteres");
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static AngleSharp.Dom.IElement SubmitButton(IRenderedComponent<ChangePasswordCard> cut) =>
        cut.Find(".mud-card-actions button");

    // The second MudTextField (current, new, confirm): its input plus its helper or error text line.
    private static AngleSharp.Dom.IElement NewPasswordField(IRenderedComponent<ChangePasswordCard> cut) =>
        cut.FindAll(".mud-input-control")[1];

    // MudForm re-renders on its own after a field changes (ErrorsChanged), so a render can land between
    // finding an element and dispatching its event, which then names a handler id that render retired
    // (bUnit UnknownEventHandlerIdException). Each find-then-dispatch therefore runs in one renderer
    // turn, where no other render can interleave.
    private static Task SubmitAsync(IRenderedComponent<ChangePasswordCard> cut) =>
        cut.InvokeAsync(() => SubmitButton(cut).ClickAsync(new MouseEventArgs()));

    private static async Task FillAsync(IRenderedComponent<ChangePasswordCard> cut, string current, string next, string confirm)
    {
        string[] values = [current, next, confirm];
        for (var index = 0; index < values.Length; index++)
        {
            var field = index;
            await cut.InvokeAsync(() => cut.FindAll("input[type=password]")[field].ChangeAsync(new ChangeEventArgs { Value = values[field] }));
        }
    }
}
