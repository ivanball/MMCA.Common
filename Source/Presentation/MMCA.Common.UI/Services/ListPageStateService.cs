using Microsoft.JSInterop;

namespace MMCA.Common.UI.Services;

/// <summary>
/// Snapshot of a list page's state for restoration after navigation.
/// Immutable — use <see langword="with"/> expressions to update.
/// </summary>
public sealed record ListPageState
{
    /// <summary>MudDataGrid 0-indexed page number.</summary>
    public int Page { get; init; }

    /// <summary>Rows per page selected by the user.</summary>
    public int PageSize { get; init; }

    /// <summary>Mobile card list 1-indexed page number.</summary>
    public int MobilePage { get; init; } = 1;

    /// <summary>
    /// Scroll offset in pixels of whichever element the page actually scrolls. For a normal paged list
    /// page that is the document (<c>document.scrollingElement.scrollTop</c>); for a page that opts into
    /// grid virtualization it is the grid's own height-bound viewport
    /// (<c>.mud-table-container</c>), because the document itself does not scroll there.
    /// </summary>
    public double ScrollPosition { get; init; }

    /// <summary>
    /// MudDataGrid sort column (the <c>SortBy</c> property name from the active <c>SortDefinition</c>).
    /// <see langword="null"/> or empty when no sort is applied.
    /// </summary>
    public string? SortColumn { get; init; }

    /// <summary>
    /// <see langword="true"/> when the active sort is descending; <see langword="false"/> otherwise.
    /// Ignored when <see cref="SortColumn"/> is <see langword="null"/> or empty.
    /// </summary>
    public bool SortDescending { get; init; }

    /// <summary>
    /// <see langword="true"/> when the user has opted into the compact (dense) grid density.
    /// Defaults to <see langword="false"/> (comfortable density). Bound in derived list pages via
    /// <c>Dense="@DenseGrid"</c>; persisted alongside paging/sort so the chosen density survives
    /// navigation, refresh, and shareable links.
    /// </summary>
    public bool DenseGrid { get; init; }

    /// <summary>
    /// Named filter values (e.g., "search" → "shirt", "status" → "Accepted").
    /// Keys are page-specific; each page decides what to save/restore.
    /// </summary>
    public IReadOnlyDictionary<string, string> Filters { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The grid's own column filters, keyed by the column's property name. The base list page saves
    /// and restores these itself (unlike <see cref="Filters"/>), so a column filter survives opening a
    /// row and coming back, a refresh and a shared link.
    /// </summary>
    public IReadOnlyDictionary<string, ColumnFilterState> ColumnFilters { get; init; } = new Dictionary<string, ColumnFilterState>();
}

/// <summary>
/// Per-circuit scoped service that preserves list page state (page number, page size,
/// scroll position, search/filter values) across in-app navigation. The synchronous
/// dictionary is the in-memory fast path; <see cref="HydrateFromSessionAsync"/> /
/// <see cref="PersistToSessionAsync"/> mirror entries through <c>sessionStorage</c>
/// (via the <c>nav-interop.js</c> module) so state survives circuit teardowns,
/// <c>forceLoad: true</c> navigations, and the SSR → WASM render-mode transition.
/// </summary>
public sealed class ListPageStateService(IJSRuntime js) : IAsyncDisposable
{
    private const string ModulePath = "./_content/MMCA.Common.UI/nav-interop.js";
    private const string SessionKeyPrefix = "mmca.lps:";

    private readonly Dictionary<string, ListPageState> _states = [];
    private readonly LazyJsModule _module = new(js, ModulePath);

    /// <summary>
    /// Returns the in-memory snapshot for <paramref name="routePath"/>, or
    /// <see langword="null"/> if none has been saved this session. Synchronous and
    /// safe to call from <c>OnInitialized</c> during SSR prerender.
    /// </summary>
    public ListPageState? GetState(string routePath) =>
        _states.GetValueOrDefault(routePath);

    /// <summary>
    /// Stores <paramref name="state"/> in the in-memory dictionary keyed by
    /// <paramref name="routePath"/>. Use <see cref="PersistToSessionAsync"/> to
    /// also write through to <c>sessionStorage</c>.
    /// </summary>
    public void SaveState(string routePath, ListPageState state) =>
        _states[routePath] = state;

    /// <summary>
    /// Updates only the scroll position for the given route, preserving all other fields.
    /// Creates a minimal entry if none exists yet (e.g., the user scrolls before the grid
    /// has fired its first <c>ServerData</c> save).
    /// </summary>
    public void UpdateScrollPosition(string routePath, double scrollPosition) =>
        _states[routePath] = _states.TryGetValue(routePath, out var existing)
            ? existing with { ScrollPosition = scrollPosition }
            : new ListPageState { ScrollPosition = scrollPosition };

    /// <summary>
    /// Loads any persisted state for <paramref name="routePath"/> from
    /// <c>sessionStorage</c> into the in-memory dictionary. Should be called from
    /// <c>OnAfterRenderAsync(firstRender: true)</c> — JS interop is unavailable during
    /// SSR prerender and the call is silently a no-op in that case.
    /// </summary>
    public async ValueTask HydrateFromSessionAsync(string routePath) =>
        await RecoverFromSessionAsync(routePath).ConfigureAwait(false);

    /// <summary>
    /// The hydrate behind <see cref="HydrateFromSessionAsync"/>, which also hands back the entry it
    /// recovered. A caller that applies the recovered state reads it from here, never back out of the
    /// dictionary: the write lands off the caller's render thread, so a save the caller makes before its
    /// own continuation runs (a list page's first load completing) can replace the entry in between.
    /// </summary>
    /// <param name="routePath">The route the state is keyed by.</param>
    /// <returns>The state read from <c>sessionStorage</c>, or <see langword="null"/> when there was none or storage was unavailable.</returns>
    internal async Task<ListPageState?> RecoverFromSessionAsync(string routePath)
    {
        try
        {
            var module = await GetModuleAsync().ConfigureAwait(false);
            if (module is null)
            {
                return null;
            }

            var persisted = await module.InvokeAsync<ListPageState?>("sessionGet", SessionKeyPrefix + routePath).ConfigureAwait(false);
            if (persisted is not null)
            {
                _states[routePath] = persisted;
            }

            return persisted;
        }
        catch (Exception ex) when (IsInteropUnavailable(ex))
        {
            // Defensive: never let storage failures break the calling page.
            return null;
        }
    }

    /// <summary>
    /// Writes the current in-memory state for <paramref name="routePath"/> through
    /// to <c>sessionStorage</c>. Silently no-ops during SSR prerender and on storage
    /// failures (Safari Private mode, quota exceeded, etc.).
    /// </summary>
    public async ValueTask PersistToSessionAsync(string routePath)
    {
        if (!_states.TryGetValue(routePath, out var state))
        {
            return;
        }

        try
        {
            var module = await GetModuleAsync().ConfigureAwait(false);
            if (module is null)
            {
                return;
            }

            await module.InvokeVoidAsync("sessionSet", SessionKeyPrefix + routePath, state).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsInteropUnavailable(ex))
        {
            // Defensive: never let storage failures break the calling page (this call is
            // fire-and-forget from DataGridListPageBase, so an escape is an unobserved fault).
        }
    }

    /// <summary>
    /// Forgets every list page's state: the in-memory dictionary and every <c>mmca.lps:*</c> entry in
    /// <c>sessionStorage</c>, leaving the tab's other keys alone. Called on sign-out and on sign-in,
    /// because the search and filters belong to the account that typed them and <c>sessionStorage</c>
    /// outlives the session in the same tab (a session that ends unseen leaves no sign-out to run).
    /// The in-memory half clears before the first await, so a caller that cannot await still drops it
    /// at once. Storage failures are swallowed like the other calls.
    /// </summary>
    public async ValueTask ClearAsync()
    {
        _states.Clear();

        try
        {
            var module = await GetModuleAsync().ConfigureAwait(false);
            if (module is null)
            {
                return;
            }

            await module.InvokeVoidAsync("sessionRemoveByPrefix", SessionKeyPrefix).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsInteropUnavailable(ex))
        {
            // Defensive: never let storage failures break sign-out, which awaits this before it
            // resets the auth state to anonymous.
        }
    }

    private async ValueTask<IJSObjectReference?> GetModuleAsync()
    {
        try
        {
            return await _module.GetOrImportAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (JSDisconnectedException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _module.DisposeAsync();

    // Prerender (InvalidOperationException), a torn-down circuit (JSDisconnectedException), a
    // browser-side failure (JSException) and an interop timeout or cancellation
    // (TaskCanceledException). The same set PendingToastService swallows.
    private static bool IsInteropUnavailable(Exception ex) =>
        ex is InvalidOperationException or JSDisconnectedException or JSException or TaskCanceledException;
}
