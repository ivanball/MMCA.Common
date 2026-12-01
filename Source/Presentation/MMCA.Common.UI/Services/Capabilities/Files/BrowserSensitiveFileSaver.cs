using Microsoft.JSInterop;

namespace MMCA.Common.UI.Services.Capabilities.Files;

/// <summary>
/// Browser <see cref="ISensitiveFileSaver"/>: hands the bytes to MMCA.Common.UI's
/// <c>file-download.js</c> as a stream, which saves them through a temporary object URL under the
/// given name. Nothing is staged on a server or device filesystem.
/// </summary>
public sealed class BrowserSensitiveFileSaver : ISensitiveFileSaver
{
    /// <summary>The browser save helper shipped with this package.</summary>
    internal const string SaveFileModulePath = "./_content/MMCA.Common.UI/file-download.js";

    private readonly IJSRuntime _js;

    /// <summary>Initializes the saver over the circuit's or the WebAssembly app's JS runtime.</summary>
    /// <param name="js">The JS runtime.</param>
    public BrowserSensitiveFileSaver(IJSRuntime js) => _js = js;

    /// <inheritdoc />
    public async Task<bool> SaveAsync(
        string fileName,
        string contentType,
        byte[] content,
        string shareTitle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var safeName = SafeFileName.Reduce(fileName)
            ?? throw new ArgumentException("The file name has no usable file name left.", nameof(fileName));

        // The reference owns the stream and disposes it.
        using var stream = new DotNetStreamReference(new MemoryStream(content));
        try
        {
            var module = await _js
                .InvokeAsync<IJSObjectReference>("import", cancellationToken, SaveFileModulePath)
                .ConfigureAwait(false);
            await using (module.ConfigureAwait(false))
            {
                await module
                    .InvokeVoidAsync("saveFile", cancellationToken, safeName, contentType, stream)
                    .ConfigureAwait(false);
            }

            return true;
        }
        catch (JSDisconnectedException)
        {
            // Circuit gone: there is no browser left to save into, so nothing was presented.
            return false;
        }
    }
}
