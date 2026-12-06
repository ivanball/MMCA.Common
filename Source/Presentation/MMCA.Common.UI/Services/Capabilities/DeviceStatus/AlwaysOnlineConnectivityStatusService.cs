namespace MMCA.Common.UI.Services.Capabilities.DeviceStatus;

/// <summary>
/// Default <see cref="IConnectivityStatusService"/>: always online, never raises the event.
/// Used by a head that registers no connectivity source; the Blazor Server, WebAssembly and MAUI
/// heads override it.
/// </summary>
public sealed class AlwaysOnlineConnectivityStatusService : IConnectivityStatusService
{
    /// <inheritdoc />
    public event EventHandler? ConnectivityChanged
    {
        add
        {
            // Never raised: connectivity is constant on this host.
        }

        remove
        {
            // Never raised: connectivity is constant on this host.
        }
    }

    /// <inheritdoc />
    public bool IsOnline => true;

    /// <inheritdoc />
    public ValueTask InitializeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}
