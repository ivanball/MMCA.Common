using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using MMCA.Common.UI.Common.Interfaces;
using MMCA.Common.UI.Services;
using MudBlazor;

namespace MMCA.Common.UI.Components.Notifications;

/// <summary>
/// Removes toasts left over from the page being left, so a toast about that page ("Item added")
/// does not follow the user onto the next one. Rendered by <c>MainLayout</c> on every head; renders
/// nothing itself.
/// </summary>
/// <remarks>
/// A toast raised in the same moment as the navigation (an action that reports its outcome and then
/// moves on, "Order created, taking you to it") is about the page being opened, so only toasts that
/// had been on screen for longer than <see cref="Grace"/> before the navigation are removed. The
/// first time each toast is seen is recorded from <see cref="ISnackbar.OnSnackbarsUpdated"/>.
/// A location change that keeps the path and rewrites only the query string or fragment (a grid sort,
/// filter or page change mirrored into the URL) does not leave the page, so it removes nothing.
/// A pinned toast (<c>IToastService.ShowPersistent</c>, or <c>ShowAction</c> with
/// <c>requireInteraction</c>) is never removed: it is promised to stay until the user dismisses it.
/// </remarks>
public sealed class StaleToastSweeper : ComponentBase, IDisposable
{
    /// <summary>How long a toast must have been on screen before a navigation counts as leaving it behind.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(750);

    private readonly Dictionary<Snackbar, DateTimeOffset> _firstSeen = [];
    private readonly Lock _sync = new();
    private string _currentPath = string.Empty;

    [Inject] private NavigationManager Navigation { get; set; } = default!;

    [Inject] private ISnackbar Snackbar { get; set; } = default!;

    [Inject] private TimeProvider TimeProvider { get; set; } = default!;

    [Inject] private IToastService Toasts { get; set; } = default!;

    /// <inheritdoc />
    public void Dispose()
    {
        Navigation.LocationChanged -= OnLocationChanged;
        Snackbar.OnSnackbarsUpdated -= OnSnackbarsUpdated;
    }

    /// <inheritdoc />
    protected override void OnInitialized()
    {
        _currentPath = Navigation.ToAbsoluteUri(Navigation.Uri).AbsolutePath;
        Navigation.LocationChanged += OnLocationChanged;
        Snackbar.OnSnackbarsUpdated += OnSnackbarsUpdated;
        OnSnackbarsUpdated();
    }

    // Snackbar updates arrive on timer threads (expiry), hence the lock.
    private void OnSnackbarsUpdated()
    {
        var now = TimeProvider.GetUtcNow();
        var shown = Snackbar.ShownSnackbars.ToHashSet();

        lock (_sync)
        {
            foreach (var snackbar in shown)
            {
                _firstSeen.TryAdd(snackbar, now);
            }

            foreach (var gone in _firstSeen.Keys.Where(snackbar => !shown.Contains(snackbar)).ToList())
            {
                _firstSeen.Remove(gone);
            }
        }
    }

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e)
    {
        var path = Navigation.ToAbsoluteUri(e.Location).AbsolutePath;
        if (string.Equals(path, _currentPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _currentPath = path;
        var cutoff = TimeProvider.GetUtcNow() - Grace;
        List<Snackbar> stale;

        lock (_sync)
        {
            stale = [.. _firstSeen
                .Where(entry => entry.Value <= cutoff && !IsPinned(entry.Key))
                .Select(entry => entry.Key)];
            foreach (var snackbar in stale)
            {
                _firstSeen.Remove(snackbar);
            }
        }

        foreach (var snackbar in stale)
        {
            Snackbar.Remove(snackbar);
        }
    }

    // A pinned toast (IToastService.ShowPersistent, or ShowAction with requireInteraction) is
    // promised to stay until the user dismisses it, and it is usually about something other than
    // the page (a push, a live poll), so a navigation never removes it. MudBlazor keeps a
    // snackbar's options internal, so the facade that raised it is asked instead; a host that
    // substitutes its own IToastService has no pinned toasts this component can recognise.
    private bool IsPinned(Snackbar snackbar) =>
        Toasts is MudToastService toasts && toasts.IsPinned(snackbar);
}
