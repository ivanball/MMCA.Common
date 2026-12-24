using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Localization;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.UI.Common;
using MMCA.Common.UI.Common.Interfaces;

namespace MMCA.Common.UI.Pages.Common;

/// <summary>
/// What a detail page does after a write the server committed when the follow-up
/// reload fails (a timeout, an open circuit, a transient 5xx). The write is done, so the page leaves
/// edit mode and says it saved; but it still holds the record and row version from before the
/// write, so it is marked stale and the next edit or write re-reads the record first, instead of
/// posting a row version the server refuses with 409/412 until a manual page reload.
/// </summary>
public sealed class CommittedWriteReload
{
    /// <summary>Gets a value indicating whether the page's record predates a write the server committed.</summary>
    public bool IsStale { get; private set; }

    /// <summary>Forgets the stale mark, once the page loaded its record from the server.</summary>
    public void Reset() => IsStale = false;

    /// <summary>
    /// Takes the reload that followed a committed write. A failed reload marks the page stale and
    /// shows <paramref name="savedButStaleMessage"/> (the write is not reported as failed).
    /// </summary>
    /// <typeparam name="TDto">The page's record type.</typeparam>
    /// <param name="reloaded">The reload's outcome.</param>
    /// <param name="toast">The page's toast service.</param>
    /// <param name="savedButStaleMessage">The page's localized "saved, but not refreshed" warning.</param>
    /// <param name="refreshed">The reloaded record when this returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when the reload succeeded.</returns>
    public bool TryAdopt<TDto>(Result<TDto> reloaded, IToastService toast, string savedButStaleMessage, [MaybeNullWhen(false)] out TDto refreshed)
    {
        if (reloaded.TryGetValue(out refreshed))
        {
            IsStale = false;
            return true;
        }

        IsStale = true;
        toast.Warning(savedButStaleMessage);
        return false;
    }

    /// <summary>
    /// Before the next edit or write: answers <paramref name="current"/> unchanged unless the page is
    /// stale, in which case it re-reads the record, so the form shows, and the write posts, what the
    /// server holds. A failed re-read is reported and the page stays stale.
    /// </summary>
    /// <typeparam name="TDto">The page's record type.</typeparam>
    /// <param name="current">The record the page holds.</param>
    /// <param name="reread">Reads the record again.</param>
    /// <param name="toast">The page's toast service.</param>
    /// <param name="localizer">The page's localizer, for the failed re-read's message.</param>
    /// <returns>The record to edit or write from, or <see langword="null"/> when the re-read failed.</returns>
    public async Task<TDto?> EnsureCurrentAsync<TDto>(
        TDto current,
        Func<Task<Result<TDto>>> reread,
        IToastService toast,
        IStringLocalizer localizer)
        where TDto : class
    {
        if (!IsStale)
        {
            return current;
        }

        var result = await reread();
        if (result.TryGetValue(out var refreshed))
        {
            IsStale = false;
            return refreshed;
        }

        result.NotifyOnFailure(toast, localizer);
        return null;
    }
}
