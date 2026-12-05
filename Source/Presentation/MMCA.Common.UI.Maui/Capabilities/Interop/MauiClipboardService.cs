using MMCA.Common.UI.Services.Capabilities.Interop;

namespace MMCA.Common.UI.Maui.Capabilities.Interop;

/// <summary>MAUI <see cref="IClipboardService"/> over <c>Clipboard.Default</c>.</summary>
public sealed class MauiClipboardService : IClipboardService
{
    /// <inheritdoc />
    public async Task<bool> SetTextAsync(string text, CancellationToken cancellationToken = default)
    {
        try
        {
            await Clipboard.Default.SetTextAsync(text).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The contract reports a failed write as false; an unsupported feature, clipboard
            // contention or a background restriction all mean exactly that (Y3: adapters answer,
            // never throw).
            return false;
        }
    }
}
