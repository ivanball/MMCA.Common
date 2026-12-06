using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Components.Forms;
using MudBlazor;

namespace MMCA.Common.UI.Services;

/// <summary>
/// The MudBlazor-backed <see cref="IAppDialogService"/>: with its sibling <see cref="MudToastService"/>,
/// one of the two facades that keep pages off MudBlazor's dialog and snackbar services; apart from
/// them only <see cref="ConfirmationDialog"/> and <c>StaleToastSweeper</c> name those services.
/// Registered by <c>AddUIShared</c> (through <c>AddCommonUiFacades</c>). Every overload opens
/// <see cref="ConfirmationDialog"/>, the Cancel-first shape; <c>DeleteConfirmation</c> goes through
/// this service too.
/// </summary>
internal sealed class MudAppDialogService(IDialogService dialogService) : IAppDialogService
{
    /// <inheritdoc />
    public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText) =>
        ConfirmAsync(title, message, confirmText, cancelText, destructive: false);

    /// <inheritdoc />
    public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText, bool destructive) =>
        ConfirmationDialog.ShowAsync(dialogService, title, message, confirmText, cancelText, destructive);

    /// <inheritdoc />
    public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText, bool destructive, string confirmTestId) =>
        ConfirmationDialog.ShowAsync(dialogService, title, message, confirmText, cancelText, destructive, confirmTestId);
}
