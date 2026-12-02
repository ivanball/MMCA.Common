using Microsoft.JSInterop;
using MMCA.Common.UI.Common;

namespace MMCA.Common.UI.Services.Capabilities;

/// <summary>
/// Lazy, prerender-safe accessor for <c>capabilities-interop.js</c>, shared by the browser
/// capability implementations (one module import per scope/circuit). Every invocation
/// swallows the JS-unavailable exception family of <see cref="JsInteropFailure.IsUnavailable"/>
/// (prerender, disconnected circuit, a throwing browser API, the JS interop timeout) and returns
/// <see langword="default"/>, mirroring <c>MauiBackNavigationBridge</c>'s degradation contract.
/// A cancellation of the caller's own token propagates.
/// </summary>
public sealed class CapabilitiesJsModule : IAsyncDisposable
{
    private const string ModulePath = "./_content/MMCA.Common.UI/capabilities-interop.js";

    private readonly LazyJsModule _module;

    /// <summary>Initializes the accessor over the host's <see cref="IJSRuntime"/>.</summary>
    public CapabilitiesJsModule(IJSRuntime jsRuntime) => _module = new LazyJsModule(jsRuntime, ModulePath);

    /// <summary>
    /// Invokes a module export, returning <see langword="default"/> when JS interop is
    /// unavailable (SSR prerender, torn-down circuit) or the call throws in the browser.
    /// </summary>
    /// <typeparam name="T">The JSON-deserializable return type of the module export.</typeparam>
    public async ValueTask<T?> InvokeOrDefaultAsync<T>(
        string identifier,
        object?[] args,
        CancellationToken cancellationToken)
    {
        try
        {
            var module = await _module.GetOrImportAsync(cancellationToken).ConfigureAwait(false);
            return await module.InvokeAsync<T>(identifier, cancellationToken, args).ConfigureAwait(false);
        }
        catch (Exception exception) when (JsInteropFailure.IsUnavailable(exception) && !cancellationToken.IsCancellationRequested)
        {
            // Prerender, a torn-down circuit, a throwing browser API, or the host's JS interop timeout:
            // the shared best-effort set. The caller's own cancellation still propagates.
            return default;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _module.DisposeAsync();
}
