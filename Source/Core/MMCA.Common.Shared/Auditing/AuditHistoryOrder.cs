namespace MMCA.Common.Shared.Auditing;

/// <summary>
/// The order one entity's recorded changes are read in, by the time each change was recorded. Taken
/// by <c>IAuditTrailReader.GetForEntityAsync</c>, the audit-history endpoint's <c>order</c> query
/// value and <c>IAuditHistoryUIService.GetPageAsync</c>; paging is applied after ordering, so page 1
/// holds the most recent changes in one order and the earliest in the other.
/// </summary>
public enum AuditHistoryOrder
{
    /// <summary>The most recent change first (the default): change time descending, then row id descending.</summary>
    NewestFirst = 0,

    /// <summary>The earliest change first: change time ascending, then row id ascending.</summary>
    OldestFirst = 1,
}
