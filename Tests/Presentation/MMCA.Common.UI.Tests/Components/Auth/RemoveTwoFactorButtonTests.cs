using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using AngleSharp.Dom;
using AwesomeAssertions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.Shared.Auth.Responses;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Components.Auth;
using MMCA.Common.UI.Services.Administration;
using Moq;

namespace MMCA.Common.UI.Tests.Components.Auth;

/// <summary>
/// bUnit tests for <see cref="RemoveTwoFactorButton"/>: who sees it, the form that wants to know how the
/// person's identity was checked before it lets anybody confirm, and what the staff member is told
/// afterwards: a refusal, or a success that says whether the person was emailed.
/// </summary>
public sealed class RemoveTwoFactorButtonTests : BunitTestBase
{
    private const UserIdentifierType TargetId = 4207;
    private const UserIdentifierType StaffId = 7151;
    private const string ButtonSelector = ".mmca-remove-two-factor-button";
    private const string FormSelector = ".mmca-remove-two-factor-form";
    private const string Check = "Passport shown on a video call";

    private readonly Mock<IUserAdminActionsUIService> _users = new();
    private readonly Mock<IToastService> _toasts = new();
    private int _removed;

    public RemoveTwoFactorButtonTests()
    {
        Services.AddSingleton(_users.Object);
        Services.AddSingleton(_toasts.Object);
        ArrangeAnswer(Result.Success(new TwoFactorRemovalResponse(PersonNotified: true)));
        SetRendererInfo(new RendererInfo("Server", isInteractive: true));
    }

    [Fact]
    public void ForStaffWhoManageUsers_TheButtonShows_AndTheFormWaits()
    {
        var cut = RenderFor(Staff());

        cut.FindAll(ButtonSelector).Should().ContainSingle();
        cut.FindAll(FormSelector).Should().BeEmpty();
    }

    [Fact]
    public void ForACallerWithoutUsersManage_NothingShows()
    {
        var cut = RenderFor(Principal(Subject(StaffId), Permission(AdministrationPermissions.ViewAsUsers)));

        cut.Markup.Trim().Should().BeEmpty();
    }

    [Fact]
    public void ForTheAccountItself_NothingShows()
    {
        var cut = RenderFor(Principal(Subject(TargetId), Permission(AdministrationPermissions.ManageUsers)));

        cut.Markup.Trim().Should().BeEmpty();
    }

    [Fact]
    public void ForStaffWhoAreViewingAsSomeone_NothingShows()
    {
        var cut = RenderFor(Principal(
            Subject(StaffId), Permission(AdministrationPermissions.ManageUsers), new Claim(AuthClaimTypes.ViewAsActor, "1")));

        cut.Markup.Trim().Should().BeEmpty();
    }

    [Fact]
    public void ForAnAnonymousCaller_NothingShows()
    {
        var cut = RenderFor(new ClaimsPrincipal(new ClaimsIdentity()));

        cut.Markup.Trim().Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void TheButton_IsNotOfferedForAnAccountKnownToHaveNoSecondFactor(bool? enabled, int buttons)
    {
        var cut = RenderAs<RemoveTwoFactorButton>(Staff(), p => p
            .Add(c => c.UserId, TargetId)
            .Add(c => c.IsTwoFactorEnabled, enabled));

        cut.FindAll(ButtonSelector).Should().HaveCount(buttons);
        cut.FindAll(FormSelector).Should().BeEmpty();
    }

    [Fact]
    public void UserId_IsRequired() =>
        typeof(RemoveTwoFactorButton).GetProperty(nameof(RemoveTwoFactorButton.UserId))!
            .GetCustomAttribute<EditorRequiredAttribute>().Should().NotBeNull();

    [Fact]
    public void TheButton_OpensAForm_ThatCannotBeConfirmedYet_AndRemovesNothing()
    {
        var cut = OpenForm();

        cut.FindAll(FormSelector).Should().ContainSingle();
        cut.FindAll("textarea").Should().ContainSingle();
        ConfirmButton(cut).HasAttribute("disabled").Should().BeTrue();
        _users.Invocations.Should().BeEmpty();
    }

    [Theory]
    [InlineData("123456789", false)]
    [InlineData("   12345678   ", false)]
    [InlineData("1234567890", true)]
    [InlineData("  1234567890  ", true)]
    public void Confirm_IsEnabledOnlyFromTenCharactersOn(string check, bool enabled)
    {
        var cut = OpenForm();

        cut.Find("textarea").Input(check);

        ConfirmButton(cut).HasAttribute("disabled").Should().Be(!enabled);
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public void Confirm_IsDisabledAboveFiveHundredCharacters(int length, bool enabled)
    {
        var cut = OpenForm();

        cut.Find("textarea").Input(new string('c', length));

        ConfirmButton(cut).HasAttribute("disabled").Should().Be(!enabled);
    }

    [Fact]
    public void Confirm_AsksTheServiceOnce_ForThatAccount_WithTheCheck_AndRaisesOnRemoved()
    {
        Confirm();

        _users.Verify(u => u.RemoveTwoFactorAsync(TargetId, Check, It.IsAny<CancellationToken>()), Times.Once);
        _removed.Should().Be(1);
    }

    [Fact]
    public void ARefusal_ShowsAnError_AndDoesNotRaiseOnRemoved()
    {
        ArrangeAnswer(Result.Failure<TwoFactorRemovalResponse>(
            Error.Conflict("Authentication.TwoFactorNotEnrolled", "Two-factor authentication is not on.", "userId")));

        var cut = Confirm();

        ErrorShown(cut).Should().BeTrue();
        _removed.Should().Be(0);
    }

    [Fact]
    public void ASuccess_SaysWhetherThePersonWasEmailed()
    {
        ArrangeAnswer(Result.Success(new TwoFactorRemovalResponse(PersonNotified: true)));
        var emailed = WordsShown(Confirm());
        _toasts.Invocations.Clear();
        ArrangeAnswer(Result.Success(new TwoFactorRemovalResponse(PersonNotified: false)));
        var notEmailed = WordsShown(Confirm());

        emailed.Should().MatchRegex("(?i)e-?mail");
        notEmailed.Should().MatchRegex("(?i)e-?mail").And.NotBe(emailed, "staff must tell the person themselves when no email went out");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASuccess_RaisesOnRemoved_AndNoErrorToast(bool notified)
    {
        ArrangeAnswer(Result.Success(new TwoFactorRemovalResponse(notified)));

        Confirm();

        ErrorToastShown().Should().BeFalse("a failed email is no failed removal");
        _removed.Should().Be(1);
    }

    // -- Helpers --
    private static ClaimsPrincipal Principal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, "jwt", ClaimTypes.Name, ClaimTypes.Role));

    private static ClaimsPrincipal Staff() => Principal(Subject(StaffId), Permission(AdministrationPermissions.ManageUsers));

    private static Claim Subject(UserIdentifierType id) => new(AuthClaimTypes.Subject, id.ToString(CultureInfo.InvariantCulture));

    private static Claim Permission(string permission) => new(AuthClaimTypes.Permission, permission);

    /// <summary>The form's action that is not its way out.</summary>
    private static IElement ConfirmButton(IRenderedComponent<RemoveTwoFactorButton> cut) =>
        cut.FindAll($"{FormSelector} button").Single(button => button.TextContent.Trim() != "Cancel");

    private void ArrangeAnswer(Result<TwoFactorRemovalResponse> answer) =>
        _users
            .Setup(u => u.RemoveTwoFactorAsync(It.IsAny<UserIdentifierType>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(answer);

    private IRenderedComponent<RemoveTwoFactorButton> RenderFor(ClaimsPrincipal user) =>
        Render<RemoveTwoFactorButton>(p => p
            .AddCascadingValue(Task.FromResult(new AuthenticationState(user)))
            .Add(c => c.UserId, TargetId)
            .Add(c => c.OnRemoved, () => _removed++));

    private IRenderedComponent<RemoveTwoFactorButton> OpenForm()
    {
        var cut = RenderFor(Staff());
        cut.Find(ButtonSelector).Click();
        return cut;
    }

    private IRenderedComponent<RemoveTwoFactorButton> Confirm()
    {
        var cut = OpenForm();
        cut.Find("textarea").Input(Check);
        ConfirmButton(cut).Click();
        return cut;
    }

    // Whether the component speaks in place or through a toast is not agreed: either counts.
    private bool ErrorShown(IRenderedComponent<RemoveTwoFactorButton> cut) =>
        cut.FindAll("[role=alert]").Any(alert => !string.IsNullOrWhiteSpace(alert.TextContent))
        || ErrorToastShown();

    private bool ErrorToastShown() =>
        _toasts.Invocations.Any(toast =>
            toast.Method.Name == nameof(IToastService.Error) || toast.Arguments.Contains(ToastSeverity.Error));

    /// <summary>Everything the staff member can read now: the component's text and every toast.</summary>
    private string WordsShown(IRenderedComponent<RemoveTwoFactorButton> cut) =>
        string.Join(
            '\n',
            cut.Nodes.Select(node => node.TextContent.Trim())
                .Concat(_toasts.Invocations.SelectMany(toast => toast.Arguments).OfType<string>()));
}
