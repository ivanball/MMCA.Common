namespace MMCA.Common.Application.Services.Query;

/// <summary>
/// Turns a page number and page size into the page actually served and its Skip/Take pair.
/// </summary>
/// <remarks>
/// <para>
/// The offset is computed in 64-bit and range-checked rather than left to 32-bit arithmetic:
/// <c>(pageNumber - 1) * pageSize</c> overflows an <see cref="int"/> for page numbers near
/// <see cref="int.MaxValue"/> and wraps NEGATIVE, and a negative <c>Skip</c> is not a benign
/// no-op — SQL Server rejects a negative <c>OFFSET</c> outright, so the request surfaces as a
/// 500 instead of the empty page that page genuinely holds.
/// </para>
/// <para>
/// <c>EntityQueryPipeline</c>, <c>EntityQueryService</c>'s pagination metadata, the handlers that
/// paginate their own queryable (the notification inbox and history reads) and the view-as grant
/// stores all page through it (<c>AuditTrailReader.GetForEntityAsync</c> still computes its own
/// offset). Callers must route through here rather than open-coding the multiply.
/// </para>
/// </remarks>
public static class PagingMath
{
    /// <summary>
    /// Clamps a requested page into the page actually served and a safe <c>Skip</c>/<c>Take</c> pair.
    /// </summary>
    /// <param name="pageNumber">The one-based page number. Values below 1 are treated as page 1.</param>
    /// <param name="pageSize">The requested page size. Clamped into <c>[1, maxPageSize]</c>.</param>
    /// <param name="maxPageSize">The ceiling this caller enforces on page size.</param>
    /// <returns>
    /// The served page number and page size with the rows to skip and to take. A page beyond the
    /// reachable offset range yields <c>Skip = 0, Take = 0</c>, which materializes the empty page
    /// that page actually holds, while the page number and size still describe the request.
    /// </returns>
    public static PageWindow Clamp(int pageNumber, int pageSize, int maxPageSize)
    {
        // A zero or negative page size would otherwise become Take(0) or a negative Take; a zero or
        // negative page number would become a negative Skip. Both arrive from callers outside the
        // API boundary's [Range] attributes, so neither can be assumed away here.
        var take = Math.Clamp(pageSize, 1, Math.Max(maxPageSize, 1));
        var page = Math.Max(pageNumber, 1);

        long skip = (long)take * (page - 1);

        return skip > int.MaxValue
            ? new PageWindow(page, take, Skip: 0, Take: 0)
            : new PageWindow(page, take, (int)skip, take);
    }
}
