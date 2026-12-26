using Microsoft.AspNetCore.Components;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Common;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Services.Account;
using MMCA.Common.UI.Services.Capabilities.Notifications;
using MMCA.Common.UI.Services.Navigation;

namespace MMCA.Common.UI.Components.Account;

/// <summary>
/// Deletes the signed-in user's account after a confirmation, signs this device out and lands on the
/// home page, which shows the outcome.
/// </summary>
public partial class DeleteMyAccountButton : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private bool _isDeleting;
    private bool _disposed;

    /// <summary>The signed-in user whose account is deleted.</summary>
    [Parameter]
    [EditorRequired]
    public UserIdentifierType UserId { get; set; }

    [Inject] private IAccountUIService Account { get; set; } = default!;

    [Inject] private IAppDialogService Dialogs { get; set; } = default!;

    [Inject] private IPendingToastService PendingToast { get; set; } = default!;

    [Inject] private IPushRegistrationService PushRegistration { get; set; } = default!;

    [Inject] private SignOutNavigator SignOutNavigator { get; set; } = default!;

    [Inject] private IToastService Toast { get; set; } = default!;

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Cancels the call in flight and releases its token source.</summary>
    /// <param name="disposing">Whether managed resources are being released.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            _cts.Cancel();
            _cts.Dispose();
        }

        _disposed = true;
    }

    private async Task DeleteAccountAsync()
    {
        var confirmed = await Dialogs.ConfirmAsync(
            L["DeleteAccount.ConfirmTitle"].Value,
            L["DeleteAccount.ConfirmMessage"].Value,
            L["Button.DeleteAccount"].Value,
            L["Button.Cancel"].Value,
            destructive: true);
        if (!confirmed || _isDeleting)
        {
            return;
        }

        _isDeleting = true;
        try
        {
            // Before the delete, while the access token still works: once the account is erased the token
            // is refused and this device would stay on the push list.
            await RunPushStepAsync(() => PushRegistration.UnregisterAsync(CancellationToken.None));

            var deleted = await Account.DeleteAsync(UserId, _cts.LifetimeToken());
            if (IsOutcomeUnknown(deleted))
            {
                // The account may be erased, so this device stays off the list; a surviving account
                // registers again at the next start.
                Toast.Warning(L["Snackbar.DeleteAccountUnknown"].Value);
                return;
            }

            if (deleted.IsFailure)
            {
                // The account survives, so this device goes back on the list.
                await RunPushStepAsync(() => PushRegistration.RegisterAsync(CancellationToken.None));
                Toast.Error(L["Snackbar.DeleteAccountFailed"].Value);
                return;
            }

            // A toast raised here dies with the page on the forced load, so it is parked for the next
            // page. Before the sign-out and on no token, because signing out can dispose this component.
            await PendingToast.QueueAsync(ToastSeverity.Success, L["Snackbar.AccountDeleted"].Value, CancellationToken.None);

            await SignOutNavigator.SignOutAsync("/");
        }
        catch (OperationCanceledException)
        {
            // Disposed, or a render mode transition. The server may have erased the account, so the
            // device is not put back on the list; a surviving account registers again at the next start.
        }
        finally
        {
            _isDeleting = false;
        }
    }

    /// <summary>
    /// Whether the failure leaves open if the account was erased: no answer arrived, the server failed
    /// while handling the request, or the token or the account was not found. The API client sends a
    /// delete again on a lost answer, and after a first try that worked the second one meets a refused
    /// token or a missing account.
    /// </summary>
    private static bool IsOutcomeUnknown(Result deleted) =>
        deleted.HasErrorType(ErrorType.Unexpected)
        || deleted.HasErrorType(ErrorType.Unavailable)
        || deleted.HasErrorType(ErrorType.Unauthorized)
        || deleted.HasErrorType(ErrorType.NotFound);

    /// <summary>Runs one push step (ADR-044): its failure never decides the account's deletion.</summary>
    private static async Task RunPushStepAsync(Func<Task> pushStep)
    {
        try
        {
            await pushStep();
        }
#pragma warning disable CA1031 // The push implementation logs its own failures
        catch
#pragma warning restore CA1031
        {
            // Best effort.
        }
    }
}
