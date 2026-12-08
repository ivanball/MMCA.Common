namespace MMCA.Common.UI.Pages.Common;

public abstract partial class DataGridListPageBase<TDto>
{
    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;

        _persistenceSubscription?.Dispose();
        UnsubscribeLocationChanged();

        await ReleaseScrollTrackingAsync();

        try
        {
            await BrowserViewportService.UnsubscribeAsync(this);
        }
#pragma warning disable CA1031 // Best-effort: JS interop may fail during app shutdown
        catch
#pragma warning restore CA1031
        {
            // Best-effort: JS interop may fail during app shutdown
        }

        await (_cts?.CancelAsync() ?? Task.CompletedTask);
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        if (disposing)
        {
            _persistenceSubscription?.Dispose();
            UnsubscribeLocationChanged();
            _cts?.Cancel();
            _cts?.Dispose();
        }

        _disposed = true;
    }

    private void UnsubscribeLocationChanged()
    {
        if (_locationHandlerRegistered)
        {
            NavigationManager.LocationChanged -= OnLocationChanged;
            _locationHandlerRegistered = false;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
