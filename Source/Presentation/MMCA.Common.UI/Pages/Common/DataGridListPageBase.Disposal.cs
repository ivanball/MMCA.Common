namespace MMCA.Common.UI.Pages.Common;

public abstract partial class DataGridListPageBase<TDto>
{
    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        // The renderer calls only this method on an IAsyncDisposable component, so a page's own
        // Dispose(bool) override runs from here.
        Dispose(true);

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
