namespace MMCA.Common.Application.Interfaces;

/// <summary>
/// Records an event that changed no data (an access, such as a personal-data export) on the same
/// change-history trail <see cref="IAuditTrailReader"/> reads, so it appears in that entity's
/// history beside its recorded changes.
/// </summary>
/// <remarks>
/// <para>
/// The trail's own recording is automatic: <c>AuditTrailSaveChangesInterceptor</c> writes a row for
/// every change to an <c>IAuditedEntity</c> as part of the save. This is the explicit counterpart
/// for the events a save never sees, and it records the same identifying columns only: entity type,
/// key, operation, who and when. It carries no property name and no before or after value, so it
/// can never become a copy of the data it describes. <see cref="RecordWithNoteAsync"/> is for an action whose
/// reason has to be kept beside it, in the words of the person who did it.
/// </para>
/// <para>
/// Always registered by <c>AddInfrastructure</c> and inert until the trail is on: with
/// <c>AuditTrail:Enabled</c> false, or in a host that never called <c>AddAuditTrail</c> (so the
/// trail table is not in the model), a call records nothing and touches no database. Rows go to the
/// database <see cref="IAuditTrailReader"/> reads for the same entity type (the database that holds
/// the entity when the type name is an entity's full CLR type name; otherwise the <c>Default</c>
/// source of the engine named by <c>AuditTrail:DataSource</c>), so what is written here is what the
/// history endpoint shows.
/// </para>
/// </remarks>
public interface IAuditTrailWriter
{
    /// <summary>
    /// Records one event against an entity's trail and saves it.
    /// </summary>
    /// <param name="entityType">
    /// The full CLR type name of the entity the event concerns (for example
    /// <c>typeof(User).FullName</c>), the value <see cref="IAuditTrailReader"/> is queried by.
    /// </param>
    /// <param name="entityKey">The invariant string form of the entity's primary key.</param>
    /// <param name="operation">
    /// The event's name (for example <c>Exported</c>); recorded as the row's operation, beside the
    /// <c>Added</c>, <c>Modified</c> and <c>Deleted</c> rows the interceptor writes. At most 16 characters, the width of the column.
    /// </param>
    /// <param name="actorId">The user who caused the event, or <see langword="null"/> for the system.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes once the row is saved (or immediately, when the trail is off).</returns>
    Task RecordAsync(
        string entityType,
        string entityKey,
        string operation,
        UserIdentifierType? actorId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records one event together with a note of the person who caused it, and says whether it was kept: for an
    /// action that must not happen unrecorded.
    /// </summary>
    /// <param name="entityType">As on <see cref="RecordAsync"/>.</param>
    /// <param name="entityKey">The invariant string form of the entity's primary key.</param>
    /// <param name="operation">The event's name, at most 16 characters.</param>
    /// <param name="actorId">The user who caused the event, or <see langword="null"/> for the system.</param>
    /// <param name="noteName">What the note is, at most 128 characters; recorded as the row's property name.</param>
    /// <param name="note">
    /// The note, recorded as the row's new value. It is shown to whoever may read the history and kept as long
    /// as it is, so it must hold no secret.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true"/> when the row was saved, <see langword="false"/> when the trail is off.</returns>
    Task<bool> RecordWithNoteAsync(
        string entityType,
        string entityKey,
        string operation,
        UserIdentifierType? actorId,
        string noteName,
        string note,
        CancellationToken cancellationToken = default);
}
