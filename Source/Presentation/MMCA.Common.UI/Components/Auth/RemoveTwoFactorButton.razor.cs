using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Localization;
using MMCA.Common.Shared.Auth;
using MMCA.Common.Shared.Auth.Permissions;
using MMCA.Common.UI.Resources;
using MMCA.Common.UI.Services.Administration;
using MudBlazor;

namespace MMCA.Common.UI.Components.Auth;

/// <summary>
/// The "Remove second factor" control for an app's administrator user page: asks how the person's identity
/// was checked, then removes the second factor of <see cref="UserId"/>. Shown only to a principal holding
/// <c>users:manage</c>, never for their own account.
/// <para>
/// Place it only where the app registered an <c>ITwoFactorRemovalService</c>; without one the endpoint answers
/// 404 and the control reports a refusal. Needs <c>AddUserAdministrationUI</c>.
/// </para>
/// </summary>
public partial class RemoveTwoFactorButton
{
    private bool _canRemove;
    private bool _open;
    private bool _removing;
    private string? _identityCheck;
    private string? _error;
    private string? _outcome;
    private Severity _outcomeSeverity;

    /// <summary>The account.</summary>
    [Parameter]
    [EditorRequired]
    public UserIdentifierType UserId { get; set; }

    /// <summary>
    /// Whether the account has a second factor, when the page knows. <see langword="false"/> hides the
    /// control, which could only be refused; <see langword="null"/> (the default) keeps offering it.
    /// </summary>
    [Parameter]
    public bool? IsTwoFactorEnabled { get; set; }

    /// <summary>Raised after the second factor was removed, for a page that shows whether one is on.</summary>
    [Parameter]
    public EventCallback OnRemoved { get; set; }

    [CascadingParameter] private Task<AuthenticationState>? AuthenticationState { get; set; }

    [Inject] private IStringLocalizer<SharedResource> L { get; set; } = default!;
    [Inject] private IUserAdminActionsUIService Users { get; set; } = default!;

    private bool IdentityCheckIsValid => _identityCheck?.Trim().Length is >= 10 and <= 500;

    /// <inheritdoc />
    protected override async Task OnParametersSetAsync()
    {
        var user = AuthenticationState is null ? null : (await AuthenticationState).User;
        _canRemove = user.HasPermissionClaim(AdministrationPermissions.ManageUsers)
            && !user.IsViewAs()
            && user?.GetUserId() != UserId;
    }

    private void Open()
    {
        _open = true;
        _error = null;
        _outcome = null;
    }

    private void Cancel()
    {
        _open = false;
        _identityCheck = null;
        _error = null;
    }

    private async Task RemoveAsync()
    {
        if (!IdentityCheckIsValid || _removing)
        {
            return;
        }

        _removing = true;
        _error = null;
        try
        {
            var result = await Users.RemoveTwoFactorAsync(UserId, _identityCheck!.Trim());
            if (!result.TryGetValue(out var removal))
            {
                _error = result.Errors is [{ Message: { Length: > 0 } reason }, ..] ? reason : L["Auth.RemoveTwoFactor.Refused"].Value;
                return;
            }

            Cancel();
            (_outcomeSeverity, _outcome) = removal.PersonNotified
                ? (Severity.Success, L["Auth.RemoveTwoFactor.Removed"].Value)
                : (Severity.Warning, L["Auth.RemoveTwoFactor.RemovedNotNotified"].Value);
        }
        finally
        {
            _removing = false;
        }

        await OnRemoved.InvokeAsync();
    }
}
