using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auditing;
using MMCA.Common.UI.Resources;

namespace MMCA.Common.UI.Components.Auditing;

/// <summary>
/// Renders an entity's recorded changes (ADR-075) as a table: when, who, what kind of change, which
/// field, the value before and the value after. Place it on a detail page inside an
/// <c>AuthorizeView</c> on the app's audit permission, and feed it a page fetcher, usually
/// <c>IAuditHistoryUIService.GetPageAsync</c> with the host's route prefix, entity alias and key.
/// </summary>
/// <remarks>
/// Nothing is fetched while the renderer is not interactive; the first interactive initialization
/// fetches page 1, and a full page offers "Load more". Every fetch takes a token cancelled when it is
/// superseded (<see cref="ReloadAsync"/>) or the panel is disposed, and a superseded response is
/// discarded.
/// </remarks>
public partial class AuditHistoryPanel : IDisposable
{
    /// <summary>
    /// The value the audit stamps record when a save carried no user: the default identifier.
    /// </summary>
    private static readonly string SystemUserValue = string.Create(CultureInfo.InvariantCulture, $"{default(UserIdentifierType)}");

    private readonly List<AuditHistoryEntryDTO> _entries = [];
    private CancellationTokenSource? _fetchCts;
    private int _generation;
    private int _loadedPage;
    private int? _failedPage;
    private bool _hasMore;
    private bool _firstPageEmpty;
    private bool _isLoading;
    private bool _disposed;
    private string? _loadedVersion;

    [Inject] private IStringLocalizer<SharedResource> L { get; set; } = default!;

    /// <summary>
    /// Gets or sets the page fetcher: 1-based page number, page size and a cancellation token in, the
    /// page's entries or a failure out. Required. The panel shows the entries in the order the fetcher
    /// returns them and appends each further page below; it never re-sorts them.
    /// </summary>
    [Parameter]
    [EditorRequired]
    public Func<int, int, CancellationToken, Task<Result<IReadOnlyList<AuditHistoryEntryDTO>>>> FetchPage { get; set; } = default!;

    /// <summary>Gets or sets the page size. Defaults to 20.</summary>
    [Parameter] public int PageSize { get; set; } = 20;

    /// <summary>Gets or sets the panel heading; defaults to the shared <c>AuditHistory.Title</c> text.</summary>
    [Parameter] public string? Title { get; set; }

    /// <summary>Gets or sets how a user id is shown; <see langword="null"/> shows the id itself.</summary>
    [Parameter] public Func<UserIdentifierType, string>? UserLabel { get; set; }

    /// <summary>Gets or sets how a property name is shown; <see langword="null"/> shows the name itself.</summary>
    [Parameter] public Func<string, string>? PropertyLabel { get; set; }

    /// <summary>Gets or sets the time zone the change times are shown in; <see langword="null"/> shows UTC.</summary>
    [Parameter] public TimeZoneInfo? DisplayTimeZone { get; set; }

    /// <summary>
    /// Gets or sets the version of the entity the page shows (its row version as text, for example).
    /// When it changes while the panel is on screen the history is fetched again, so a change made by
    /// a button on the same page appears without reopening it. <see langword="null"/> (the default)
    /// never triggers a fetch, and neither does the same value again, however often the page re-renders.
    /// </summary>
    [Parameter] public string? EntityVersion { get; set; }

    /// <summary>
    /// Clears the rows, cancels any fetch in flight and fetches page 1 again. A response for the
    /// superseded fetch is discarded.
    /// </summary>
    /// <returns>A task that completes when page 1 has been fetched.</returns>
    public Task ReloadAsync()
    {
        _entries.Clear();
        _loadedPage = 0;
        _hasMore = false;
        _firstPageEmpty = false;
        _failedPage = null;
        return LoadPageAsync(1);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Cancels the fetch in flight. Overrides release their own resources and then call the base.</summary>
    /// <param name="disposing">True when called from <see cref="Dispose()"/>.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            _fetchCts?.Cancel();
            _fetchCts?.Dispose();
        }

        _disposed = true;
    }

    /// <inheritdoc />
    protected override void OnParametersSet()
    {
        if (FetchPage is null)
        {
            throw new InvalidOperationException("AuditHistoryPanel requires a FetchPage delegate.");
        }
    }

    /// <inheritdoc />
    /// <remarks>A missing <see cref="FetchPage"/> fetches nothing here; <see cref="OnParametersSet"/> reports it.</remarks>
    protected override Task OnInitializedAsync()
    {
        _loadedVersion = EntityVersion;
        return RendererInfo.IsInteractive && FetchPage is not null ? LoadPageAsync(1) : Task.CompletedTask;
    }

    /// <inheritdoc />
    protected override Task OnParametersSetAsync()
    {
        if (EntityVersion is null || string.Equals(EntityVersion, _loadedVersion, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        // The first version to arrive after the panel opened is the one page 1 was fetched with.
        var isChange = _loadedVersion is not null;
        _loadedVersion = EntityVersion;
        return isChange && RendererInfo.IsInteractive ? ReloadAsync() : Task.CompletedTask;
    }

    private Task LoadMoreAsync() => LoadPageAsync(_loadedPage + 1);

    private Task RetryAsync() => _failedPage is { } page ? LoadPageAsync(page) : Task.CompletedTask;

    private async Task LoadPageAsync(int page)
    {
        if (_disposed)
        {
            return;
        }

        // The generation moves first, so a superseded response that lands while the cancel below
        // runs is already stale.
        var generation = ++_generation;
        var previous = _fetchCts;
        var cts = new CancellationTokenSource();
        _fetchCts = cts;
        var token = cts.Token;
        if (previous is not null)
        {
            await previous.CancelAsync();
            previous.Dispose();
            if (generation != _generation || _disposed)
            {
                return;
            }
        }

        _isLoading = true;
        _failedPage = null;
        StateHasChanged();

        try
        {
            var result = await FetchPage(page, PageSize, token);
            if (generation != _generation)
            {
                return;
            }

            if (!result.TryGetValue(out var entries))
            {
                _failedPage = page;
                return;
            }

            _entries.AddRange(entries);
            _loadedPage = page;
            _hasMore = entries.Count == PageSize;
            _firstPageEmpty = page == 1 && entries.Count == 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Superseded or disposed: the newer fetch (or nobody) owns the panel now.
        }
        finally
        {
            if (generation == _generation)
            {
                _isLoading = false;
                if (!_disposed)
                {
                    StateHasChanged();
                }
            }
        }
    }

    private string WhenText(AuditHistoryEntryDTO entry)
    {
        var zone = DisplayTimeZone ?? TimeZoneInfo.Utc;
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(entry.ChangedOn, DateTimeKind.Utc), zone);

        // The system's own name for UTC is a long English phrase in every language of the app.
        var zoneName = zone.Equals(TimeZoneInfo.Utc) ? "UTC" : zone.StandardName;
        return $"{local.ToString("g", CultureInfo.CurrentCulture)} {zoneName}";
    }

    private string WhoText(AuditHistoryEntryDTO entry)
    {
        if (entry.ChangedBy is not { } userId)
        {
            return L["AuditHistory.System"];
        }

        return UserLabel?.Invoke(userId) ?? string.Create(CultureInfo.InvariantCulture, $"{userId}");
    }

    private string FieldText(AuditHistoryEntryDTO entry)
    {
        if (entry.PropertyName is not { } name)
        {
            return string.Empty;
        }

        return PropertyLabel?.Invoke(name) ?? name;
    }

    // A save without a user (a background service, the system) stamps the default id, so "0" in a
    // who-did-it column names nobody: say "System", as the "Changed by" column does. Every other
    // value is shown as it was recorded.
    private string? ValueText(AuditHistoryEntryDTO entry, string? value)
    {
        var namesUser = string.Equals(entry.PropertyName, "LastModifiedBy", StringComparison.Ordinal)
            || string.Equals(entry.PropertyName, "DeletedBy", StringComparison.Ordinal);
        return namesUser && string.Equals(value, SystemUserValue, StringComparison.Ordinal) ? L["AuditHistory.System"] : value;
    }
}
