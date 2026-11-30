using System.Runtime.InteropServices;

namespace MMCA.Common.Application.Services.Query;

/// <summary>
/// The page a request resolves to once <see cref="PagingMath.Clamp"/> has clamped it: the page
/// number and page size actually served, and the <c>Skip</c>/<c>Take</c> pair that reads it.
/// </summary>
/// <remarks>
/// One record carries both halves so a caller reports exactly the page it read: the pagination
/// metadata takes <see cref="PageNumber"/> and <see cref="PageSize"/>, the query takes
/// <see cref="Skip"/> and <see cref="Take"/>, and neither re-derives the clamp.
/// </remarks>
/// <param name="PageNumber">The one-based page number served; never below 1.</param>
/// <param name="PageSize">The page size served; always within <c>[1, maxPageSize]</c>.</param>
/// <param name="Skip">The number of rows to skip.</param>
/// <param name="Take">
/// The number of rows to take: <see cref="PageSize"/>, or 0 for a page beyond the reachable offset
/// range, which materializes the empty page that page actually holds. <see cref="PageSize"/> stays
/// the clamped request in that case, so the metadata never advertises a zero page size.
/// </param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct PageWindow(int PageNumber, int PageSize, int Skip, int Take);
