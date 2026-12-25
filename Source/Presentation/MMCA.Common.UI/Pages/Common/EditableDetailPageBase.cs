using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.DTOs;
using MMCA.Common.UI.Common;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Components.Forms;
using MudBlazor;

namespace MMCA.Common.UI.Pages.Common;

/// <summary>
/// Base class for an admin detail page that shows one record, edits it inline and deletes it, over the
/// record's <see cref="IEntityService{TEntityDTO, TIdentifierType}"/>. It owns the script such a page
/// otherwise repeats: load by route id, open the editor, validate and save, read the saved record back,
/// confirm and delete.
/// </summary>
/// <remarks>
/// <para>
/// The page supplies its fields (<see cref="LoadEditModel"/>, <see cref="ApplyEdit"/>), its service, its
/// localizer and its list route. It binds <c>@ref="Form"</c> on its <see cref="MudForm"/> and
/// <c>@ref="DeleteDialog"</c> on its <see cref="DeleteConfirmation"/>, renders
/// <c>DetailLoadStateContent</c> until <see cref="DetailPageBase.LoadState"/> is loaded, and calls
/// <see cref="DetailPageBase.MarkDirty"/> from each field.
/// </para>
/// <para>
/// Its resources define <c>Snackbar.Updated</c>, <c>Snackbar.SavedRefreshFailed</c> and
/// <c>Snackbar.Deleted</c>.
/// </para>
/// <para>
/// A save the server committed ends the edit even when the record cannot be read back. The page then
/// holds an old row version, so the next edit or write reads the record again first (see
/// <see cref="CommittedWriteReload"/>).
/// </para>
/// <para>
/// Every step belongs to the record it started on: once the route names another one, a late answer
/// changes nothing.
/// </para>
/// </remarks>
/// <typeparam name="TRecord">The record's DTO.</typeparam>
/// <typeparam name="TIdentifierType">The type of the record's id.</typeparam>
public abstract class EditableDetailPageBase<TRecord, TIdentifierType> : DetailPageBase
    where TRecord : class, IBaseDTO<TIdentifierType>
    where TIdentifierType : notnull
{
    private readonly CommittedWriteReload _writeReload = new();
    private TIdentifierType? _loadedId;
    private bool _loadStarted;

    /// <summary>Gets or sets the record's id, from the route.</summary>
    [Parameter] public TIdentifierType Id { get; set; } = default!;

    /// <summary>Gets or sets the toast service the page reports through.</summary>
    [Inject] protected IToastService Toast { get; set; } = default!;

    /// <summary>Gets or sets the navigation manager a deleted record is left through.</summary>
    [Inject] protected NavigationManager NavigationManager { get; set; } = default!;

    /// <summary>Gets or sets the record the page shows, or <see langword="null"/> when it holds none.</summary>
    protected TRecord? Record { get; set; }

    /// <summary>Gets or sets a value indicating whether a save or a delete is in flight. A page's own writes set it too, and its buttons bind <c>Disabled</c> to it.</summary>
    protected bool IsSaving { get; set; }

    /// <summary>Gets or sets the page's edit form. The page binds it with <c>@ref="Form"</c>.</summary>
    protected MudForm? Form { get; set; }

    /// <summary>Gets or sets the page's delete confirmation. The page binds it with <c>@ref="DeleteDialog"</c>.</summary>
    protected DeleteConfirmation? DeleteDialog { get; set; }

    /// <summary>Gets the client the record is read, updated and deleted through.</summary>
    protected abstract IEntityService<TRecord, TIdentifierType> Service { get; }

    /// <summary>Gets the page's localizer.</summary>
    protected abstract IStringLocalizer Localizer { get; }

    /// <summary>Gets the route of the list a deleted record returns to.</summary>
    protected abstract string ListPath { get; }

    /// <summary>Gets a value indicating whether the record is read with its children. Defaults to <see langword="true"/>.</summary>
    protected virtual bool IncludeChildren => true;

    /// <summary>The name the delete confirmation shows for a record.</summary>
    /// <param name="record">The record about to be deleted.</param>
    /// <returns>The display name.</returns>
    protected abstract string NameOf(TRecord record);

    /// <summary>Copies the record into the page's edit model.</summary>
    /// <param name="record">The record as the server last returned it.</param>
    protected abstract void LoadEditModel(TRecord record);

    /// <summary>Builds the record to post: the one shown with the edit model's values.</summary>
    /// <param name="record">The record as the server last returned it, row version included.</param>
    /// <returns>The changed record.</returns>
    protected abstract TRecord ApplyEdit(TRecord record);

    /// <summary>
    /// Checks a rule that spans several fields, once the form itself is valid.
    /// </summary>
    /// <returns>The localized warning that stops the save, or <see langword="null"/> to continue.</returns>
    protected virtual string? CheckEdit() => null;

    /// <summary>
    /// Runs the page's further reads after a load adopted the record. After each await, a page checks
    /// <c>LoadGuard.IsCurrent(generation)</c> before it changes its state.
    /// </summary>
    /// <param name="record">The record that was loaded.</param>
    /// <param name="generation">The load's generation.</param>
    /// <param name="cancellationToken">The load's token.</param>
    /// <returns>A task that completes when the page has what it needs.</returns>
    protected virtual Task OnRecordLoadedAsync(TRecord record, int generation, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>Lets the page take values from the record a save read back.</summary>
    /// <param name="record">The saved record.</param>
    protected virtual void OnRecordSaved(TRecord record)
    {
    }

    /// <summary>Sends the delete. Override it when the endpoint needs more than the id.</summary>
    /// <param name="record">The record to delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success, or the API's failure.</returns>
    protected virtual Task<Result> SendDeleteAsync(TRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);

        return Service.DeleteAsync(record.Id, cancellationToken);
    }

    /// <inheritdoc />
    protected override Task OnParametersSetAsync()
    {
        if (_loadStarted && EqualityComparer<TIdentifierType>.Default.Equals(Id, _loadedId))
        {
            return Task.CompletedTask;
        }

        _loadStarted = true;
        _loadedId = Id;
        return LoadAsync();
    }

    /// <summary>
    /// Loads the record the route names. A failure is stated by the page body, which offers a retry
    /// through this method, so it raises no toast.
    /// </summary>
    /// <returns>A task that completes when the load ended or was superseded.</returns>
    protected async Task LoadAsync()
    {
        var (token, generation) = BeginLoad();

        try
        {
            var result = await Service.GetByIdAsync(Id, IncludeChildren, token);
            if (CompleteLoad(generation, result) && result.TryGetValue(out var record))
            {
                Record = record;
                _writeReload.Reset();
                await OnRecordLoadedAsync(record, generation, token);
            }
            else if (LoadGuard.IsCurrent(generation))
            {
                Record = null;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded, disposed, or a render mode transition.
        }
    }

    /// <summary>Opens the editor on the record, reading it again first when the page is stale.</summary>
    /// <returns>A task that completes when the editor is open or the read failed.</returns>
    protected async Task StartEditingAsync()
    {
        try
        {
            if (await EnsureCurrentRecordAsync() is { } current)
            {
                LoadEditModel(current);
                BeginEdit();
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed, another record, or a render mode transition.
        }
    }

    /// <summary>Validates and posts the edit, then shows the record the server holds.</summary>
    /// <returns>A task that completes when the save ended.</returns>
    protected async Task SaveChangesAsync()
    {
        if (Record is not { } record || Form is null || IsSaving)
        {
            return;
        }

        var token = PageToken;
        await Form.ValidateAsync();
        if (!Form.IsValid)
        {
            Toast.Warning(ErrorMessages.ValidationError);
            return;
        }

        if (CheckEdit() is { } problem)
        {
            Toast.Warning(problem);
            return;
        }

        IsSaving = true;
        try
        {
            var updated = await Service.UpdateAsync(ApplyEdit(record), token);
            token.ThrowIfCancellationRequested();
            if (updated.IsFailure)
            {
                updated.NotifyOnFailure(Toast, Localizer);
                return;
            }

            // The write is committed from here on, so the edit ends whatever the read back answers.
            var reloaded = await Service.GetByIdAsync(record.Id, IncludeChildren, token);
            token.ThrowIfCancellationRequested();
            if (reloaded.IsNotFound())
            {
                CompleteLoad(BeginLoad().Generation, reloaded);
                Record = null;
                Toast.Success(Localizer["Snackbar.Updated"]);
            }
            else if (TryAdoptAfterWrite(reloaded, Localizer["Snackbar.SavedRefreshFailed"]))
            {
                OnRecordSaved(Record);
                Toast.Success(Localizer["Snackbar.Updated"]);
            }

            EndEdit();
        }
        catch (OperationCanceledException)
        {
            // Disposed, another record, or a render mode transition.
        }
        finally
        {
            IsSaving = false;
        }
    }

    /// <summary>
    /// Asks for the confirmation, deletes the record and returns to the list. Does nothing while another
    /// write is in flight.
    /// </summary>
    /// <returns>A task that completes when the delete ended.</returns>
    protected async Task DeleteRecordAsync()
    {
        if (Record is not { } record || DeleteDialog is null || IsSaving)
        {
            return;
        }

        var token = PageToken;
        if (!await DeleteDialog.ShowAsync(NameOf(record)) || IsSaving)
        {
            return;
        }

        // The click's own render ended with the confirmation, so the disabled buttons need this one.
        IsSaving = true;
        StateHasChanged();
        try
        {
            var deleted = await SendDeleteAsync(record, token);
            token.ThrowIfCancellationRequested();
            if (deleted.IsFailure)
            {
                deleted.NotifyOnFailure(Toast, Localizer);
                return;
            }

            // Nothing is left to save, so the unsaved-changes guard must not hold the navigation.
            EndEdit();
            Toast.Success(Localizer["Snackbar.Deleted"]);
            NavigateToList();
        }
        catch (OperationCanceledException)
        {
            // Disposed, another record, or a render mode transition.
        }
        finally
        {
            IsSaving = false;
        }
    }

    /// <summary>Goes to the record's list.</summary>
    protected void NavigateToList() => NavigationManager.NavigateTo(ListPath);

    /// <summary>
    /// The record to edit or write from: the one shown, read again first when the page is stale. For a
    /// page's own writes. Throws <see cref="OperationCanceledException"/> when the page moved on.
    /// </summary>
    /// <returns>The current record, or <see langword="null"/> when there is none or the read failed (reported).</returns>
    protected async Task<TRecord?> EnsureCurrentRecordAsync()
    {
        if (Record is not { } shown)
        {
            return null;
        }

        var token = PageToken;
        var current = await _writeReload.EnsureCurrentAsync(
            shown,
            () => Service.GetByIdAsync(shown.Id, IncludeChildren, token),
            Toast,
            Localizer);
        token.ThrowIfCancellationRequested();

        if (current is not null)
        {
            Record = current;
        }

        return current;
    }

    /// <summary>
    /// Takes the read that followed a committed write. On a failure the page keeps its record, is marked
    /// stale and shows <paramref name="savedButStaleMessage"/>.
    /// </summary>
    /// <param name="reloaded">The read's outcome.</param>
    /// <param name="savedButStaleMessage">The localized "saved, but not refreshed" warning.</param>
    /// <returns><see langword="true"/> when the page shows the record read back.</returns>
    [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(Record))]
    protected bool TryAdoptAfterWrite(Result<TRecord> reloaded, string savedButStaleMessage)
    {
        if (!_writeReload.TryAdopt(reloaded, Toast, savedButStaleMessage, out var refreshed))
        {
            return false;
        }

        Record = refreshed;
        return true;
    }
}
