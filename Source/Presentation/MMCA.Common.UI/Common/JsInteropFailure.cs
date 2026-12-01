using Microsoft.JSInterop;

namespace MMCA.Common.UI.Common;

/// <summary>
/// The one definition of "JS interop could not do its job here", shared by every best-effort interop
/// call in the framework so the set cannot drift between copies again.
/// </summary>
internal static class JsInteropFailure
{
    /// <summary>
    /// Whether <paramref name="exception"/> means the interop call could not complete, which a
    /// best-effort caller absorbs rather than letting it escape a component lifecycle (where it would
    /// end a Blazor Server circuit) or an event handler (fatal on a MAUI head).
    /// </summary>
    /// <param name="exception">The exception the interop call threw.</param>
    /// <returns>
    /// <see langword="true"/> for: <see cref="InvalidOperationException"/> (no interop on this renderer:
    /// SSR prerender, a render-mode transition, a disposed dispatcher);
    /// <see cref="JSDisconnectedException"/> (the circuit was torn down mid-call);
    /// <see cref="JSException"/> (the script or module is missing, or the call threw in the browser);
    /// and <see cref="OperationCanceledException"/>, which covers the
    /// <see cref="TaskCanceledException"/> an interop call throws when it exceeds the host's JS
    /// interop timeout or its token is cancelled. A caller that must let its OWN cancellation
    /// propagate adds <c>!cancellationToken.IsCancellationRequested</c> to its filter.
    /// </returns>
    public static bool IsUnavailable(Exception exception) =>
        exception is InvalidOperationException
            or JSDisconnectedException
            or JSException
            or OperationCanceledException;
}
