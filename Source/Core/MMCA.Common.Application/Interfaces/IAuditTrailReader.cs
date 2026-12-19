using MMCA.Common.Shared.Auditing;

namespace MMCA.Common.Application.Interfaces;

/// <summary>
/// Reads the recorded change history of one entity. Registered by <c>AddAuditTrail</c>; a host that
/// never opted in has no implementation to resolve.
/// </summary>
/// <remarks>
/// <para>
/// The framework ships the read and an opt-in exposure: a host mounts the endpoint by deriving a
/// one-line controller from <c>AuditHistoryControllerBase</c> (MMCA.Common.API), which names the
/// entity types it serves and is gated by the <c>audit:view</c> permission. A host that derives none
/// exposes nothing, and a consumer remains free to wrap this reader in its own query instead.
/// </para>
/// <para>
/// Rows come back in the order the caller asks for (<see cref="AuditHistoryOrder"/>): newest first by
/// default, so the first page is the most recent activity, or oldest first, so the first page is the
/// earliest.
/// </para>
/// </remarks>
public interface IAuditTrailReader
{
    /// <summary>
    /// Returns one page of the change history recorded for a single entity, in the requested order.
    /// </summary>
    /// <param name="entityType">
    /// The full CLR type name of the entity, as recorded on the trail row (for example
    /// <c>typeof(Order).FullName</c>).
    /// </param>
    /// <param name="entityKey">
    /// The invariant string form of the entity's primary key; the parts of a composite key joined
    /// with <c>|</c> in the model's key order.
    /// </param>
    /// <param name="page">
    /// The 1-based page number; values below 1 are treated as 1, and a page whose offset exceeds
    /// <see cref="int.MaxValue"/> rows returns an empty list.
    /// </param>
    /// <param name="pageSize">The page size, clamped to 1..500.</param>
    /// <param name="order">
    /// The row order: <see cref="AuditHistoryOrder.NewestFirst"/> (the default) is change time
    /// descending, then row id descending; <see cref="AuditHistoryOrder.OldestFirst"/> is change time
    /// ascending, then row id ascending. Paging is applied after ordering, so page 1 of
    /// <see cref="AuditHistoryOrder.OldestFirst"/> holds the earliest changes.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The recorded changes for that entity, or an empty list when it has no history.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="order"/> is not a defined <see cref="AuditHistoryOrder"/> value.
    /// </exception>
    Task<IReadOnlyList<AuditHistoryEntryDTO>> GetForEntityAsync(
        string entityType,
        string entityKey,
        int page = 1,
        int pageSize = 50,
        AuditHistoryOrder order = AuditHistoryOrder.NewestFirst,
        CancellationToken cancellationToken = default);
}
