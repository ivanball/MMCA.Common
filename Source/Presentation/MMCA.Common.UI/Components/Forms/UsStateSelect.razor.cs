using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MMCA.Common.Shared.ValueObjects.Contact;
using MMCA.Common.UI.Services;

namespace MMCA.Common.UI.Components.Forms;

/// <summary>
/// A picker for the state of a United States address: it lists the USPS regions by name, binds the
/// two-letter code the server's validation accepts, and can be typed into by name or by code.
/// </summary>
public sealed partial class UsStateSelect : IAsyncDisposable
{
    /// <summary>The module path, as bUnit tests set it up.</summary>
    internal const string ModulePath = "./_content/MMCA.Common.UI/us-state-select.js";

    private ElementReference _root;
    private LazyJsModule? _module;
    private DotNetObjectReference<UsStateSelect>? _self;
    private bool _disposed;

    [Inject] private IJSRuntime JS { get; set; } = default!;

    /// <summary>Gets or sets the selected region's two-letter code.</summary>
    [Parameter] public string? Value { get; set; }

    /// <summary>Gets or sets the callback raised when another region is selected.</summary>
    [Parameter] public EventCallback<string?> ValueChanged { get; set; }

    /// <summary>Gets or sets the field's label.</summary>
    [Parameter] public string? Label { get; set; }

    /// <summary>Gets or sets a value indicating whether a region has to be selected.</summary>
    [Parameter] public bool Required { get; set; }

    /// <summary>Gets or sets the message shown when a required selection is missing.</summary>
    [Parameter] public string? RequiredError { get; set; }

    /// <summary>Gets or sets a value indicating whether the field is disabled.</summary>
    [Parameter] public bool Disabled { get; set; }

    /// <summary>Gets or sets the CSS classes of the field.</summary>
    [Parameter] public string? Class { get; set; }

    /// <summary>Gets or sets the further attributes of the field (<c>autocomplete</c>, a test id).</summary>
    [Parameter(CaptureUnmatchedValues = true)]
    public IReadOnlyDictionary<string, object>? AdditionalAttributes { get; set; }

    /// <summary>Selects what was typed, when it names a region. Called by <c>us-state-select.js</c>.</summary>
    /// <param name="typed">Everything typed without a pause.</param>
    /// <returns>A task that completes when the selection was raised.</returns>
    [JSInvokable]
    public Task OnTypedAsync(string typed) =>
        Disabled || UsStateTypeAhead.Find(typed ?? string.Empty, Value) is not { } code
            ? Task.CompletedTask
            : InvokeAsync(() => SelectAsync(code));

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // The listener goes with the element it is attached to.
        _self?.Dispose();
        if (_module is not null)
        {
            await _module.DisposeAsync();
        }
    }

    /// <inheritdoc />
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
        {
            return;
        }

        _module = new LazyJsModule(JS, ModulePath);
        _self = DotNetObjectReference.Create(this);
        try
        {
            var module = await _module.GetOrImportAsync();
            await module.InvokeVoidAsync("listen", _root, _self);
        }
        catch (JSDisconnectedException)
        {
            // Circuit gone; nobody is typing.
        }
        catch (JSException)
        {
            // Without the script the list still opens, and the arrow keys, mouse and tap still select.
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            // Left the page while the script was loading.
        }
    }

    private static string? NameOf(string? code) =>
        UsPostalRegions.All.FirstOrDefault(region => string.Equals(region.Code, code, StringComparison.OrdinalIgnoreCase))?.Name ?? code;

    private Task SelectAsync(string? code) =>
        string.Equals(code, Value, StringComparison.Ordinal) ? Task.CompletedTask : ValueChanged.InvokeAsync(code);
}
