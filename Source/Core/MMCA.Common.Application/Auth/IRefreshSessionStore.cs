using MMCA.Common.Domain.Auth;

namespace MMCA.Common.Application.Auth;

/// <summary>
/// Persistence for <see cref="RefreshSession"/> rows: one hashed refresh session per signed-in device.
/// <para>
/// The contract is deliberately narrow. Sessions are looked up by hash (never by token), listed per
/// user for the cap and for family revocation, among the other read-only queries below (by id, the
/// sign-in history, the live-session counts), and mutated only through
/// <see cref="RefreshSession.Revoke"/>, <see cref="RefreshSession.RecordDevice"/> and (for an erasure)
/// <see cref="RefreshSession.Anonymize"/> on instances this store returned, so an implementation that
/// tracks its entities (the shipped EF one) persists those changes with no update method at all.
/// <see cref="TryRotateAsync"/> and <see cref="RevokeSignInAsync"/> are the exceptions: a rotation
/// and the sign-out that may race one are decided by a write the store itself arbitrates.
/// </para>
/// <para>
/// Implementations must return <b>tracked</b> instances from every lookup except
/// <see cref="FindByIdUntrackedAsync"/>, which is untracked by design and for reading only: a
/// no-tracking read elsewhere would take revocations and rotations and drop them silently at save time.
/// </para>
/// </summary>
public interface IRefreshSessionStore
{
    /// <summary>Stages a new session for insertion.</summary>
    /// <param name="session">The session to add.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task AddAsync(RefreshSession session, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds the session whose token hash matches, revoked and expired rows included. Returning
    /// revoked rows is load-bearing: a rotated token that comes back is found on its revoked row,
    /// which is the reuse signal (BR-206). A store that filtered them out would report replay as
    /// "unknown token" and never revoke the family.
    /// </summary>
    /// <param name="tokenHash">The hash produced by <see cref="RefreshSession.HashToken"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The session, or null when no row carries that hash.</returns>
    Task<RefreshSession?> FindByTokenHashAsync(string tokenHash, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the user's un-revoked sessions (expired ones included, since they still occupy a row),
    /// oldest first, so the caller can revoke a family or evict past the per-user cap deterministically.
    /// </summary>
    /// <param name="userId">The user whose sessions to list.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<IReadOnlyList<RefreshSession>> GetUnrevokedByUserAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns EVERY session row the user holds, revoked and expired ones included, oldest first, as
    /// tracked instances. Account erasure needs the whole set: a revoked row still carries the
    /// personal data captured at issue time (<see cref="RefreshSession.IpAddress"/> and
    /// <see cref="RefreshSession.UserAgent"/>), so anonymizing only the un-revoked rows would leave the
    /// rest behind.
    /// </summary>
    /// <param name="userId">The user whose sessions to list.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The user's sessions, oldest first; empty when the user holds none.</returns>
    Task<IReadOnlyList<RefreshSession>> GetAllByUserAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the user's newest <paramref name="maxSignIns"/> sign-ins, newest first by
    /// <see cref="RefreshSessionSignIn.StartedAt"/>, aggregated in the store: one entry per
    /// <see cref="RefreshSession.SignInId"/> with its earliest issue instant and only its newest row,
    /// so a sign-in that rotated a thousand times costs one row, not a thousand. A row with no
    /// <see cref="RefreshSession.SignInId"/> (written before the column existed) is its own sign-in
    /// unless it was rotated away, in which case its successor stands for it and it is left out.
    /// <para>
    /// The returned heads are for reading only (the shipped EF store reads them untracked), so a
    /// mutation on one is never persisted. An implementation must bound what it reads by
    /// <paramref name="maxSignIns"/>, never by the user's total row count.
    /// </para>
    /// </summary>
    /// <param name="userId">The user whose sign-ins to aggregate.</param>
    /// <param name="maxSignIns">The most sign-ins to return; must be positive.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>At most <paramref name="maxSignIns"/> sign-ins, newest first.</returns>
    Task<IReadOnlyList<RefreshSessionSignIn>> GetRecentSignInsAsync(
        UserIdentifierType userId,
        int maxSignIns,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns when each of <paramref name="signInIds"/> started: the earliest
    /// <see cref="RefreshSession.CreatedAt"/> among the rows <paramref name="userId"/> still holds with
    /// that <see cref="RefreshSession.SignInId"/>, revoked and expired rows included. A rotation opens a
    /// new row, so a live row alone says when the device last renewed, not when it signed in.
    /// <para>
    /// The user is part of the lookup, so a sign-in of another account is absent, as is one with no row
    /// left. The read is bounded by the sign-ins asked for, never by the user's total row count.
    /// </para>
    /// </summary>
    /// <param name="userId">The user the sign-ins belong to.</param>
    /// <param name="signInIds">The sign-ins to read; duplicates count once.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The start of each requested sign-in that has at least one row.</returns>
    Task<IReadOnlyDictionary<Guid, DateTime>> GetSignInStartsAsync(
        UserIdentifierType userId,
        IReadOnlyCollection<Guid> signInIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the distinct users holding at least one LIVE session at <paramref name="now"/>: not
    /// revoked and <c>ExpiresAt</c> strictly after <paramref name="now"/>
    /// (<see cref="RefreshSession.IsActiveAt"/>), at most <paramref name="limit"/> of them. One query,
    /// evaluated and bounded in the store; a caller that must know whether the set was cut asks for
    /// one more than it accepts.
    /// </summary>
    /// <param name="now">The UTC instant that decides which sessions have expired.</param>
    /// <param name="limit">The most users to return; must be positive.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Each such user exactly once, in no particular order, at most <paramref name="limit"/> of them.</returns>
    Task<IReadOnlyList<UserIdentifierType>> GetUserIdsWithLiveSessionsAsync(
        DateTime now,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the users holding a LIVE session (as <see cref="GetUserIdsWithLiveSessionsAsync"/>
    /// defines it) as an unexecuted query that composes into a query over
    /// <paramref name="userEntityType"/>, so a roster filter runs as one subquery in the database
    /// instead of shipping every signed-in id to the server. Composition is only valid when both
    /// tables live behind the same context instance, so the store answers <see langword="null"/>
    /// whenever <paramref name="userEntityType"/> does not resolve to the same physical data source
    /// as the sessions (a database-per-service host can split them), or the store cannot compose at
    /// all; the caller then falls back to a bounded id list.
    /// </summary>
    /// <param name="userEntityType">The CLR type of the user entity the query will be composed into.</param>
    /// <param name="now">The UTC instant that decides which sessions have expired.</param>
    /// <returns>The composable query, or <see langword="null"/> when it cannot be composed.</returns>
    IQueryable<UserIdentifierType>? QueryUserIdsWithLiveSessions(Type userEntityType, DateTime now);

    /// <summary>
    /// Counts the LIVE sessions (as <see cref="GetUserIdsWithLiveSessionsAsync"/> defines them) of each
    /// of <paramref name="userIds"/> in one grouped query, never one query per user. A requested user
    /// with no live session is absent from the result.
    /// </summary>
    /// <param name="userIds">The users to count; duplicates count once.</param>
    /// <param name="now">The UTC instant that decides which sessions have expired.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The live-session count per requested user that has at least one.</returns>
    Task<IReadOnlyDictionary<UserIdentifierType, int>> CountLiveSessionsByUserAsync(
        IReadOnlyCollection<UserIdentifierType> userIds,
        DateTime now,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds one of <paramref name="userId"/>'s sessions by its identifier, revoked and expired rows
    /// included. The user is part of the lookup rather than a check the caller does afterwards: a
    /// session id is a value a client hands back, so scoping the query to the owner is what makes
    /// another account's id indistinguishable from a nonexistent one.
    /// </summary>
    /// <param name="id">The session identifier (the token's <c>sid</c> claim, or a row from a device list).</param>
    /// <param name="userId">The user the session must belong to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The tracked session, or null when no such row belongs to that user.</returns>
    Task<RefreshSession?> FindByIdAsync(
        Guid id,
        UserIdentifierType userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-reads a session by its identifier as the database holds it now, bypassing any tracked copy,
    /// revoked and expired rows included. The rotation loser needs this: its tracked instance was read
    /// before the winner's conditional update and still shows the row live, so only a fresh read can
    /// tell when (and why) the row was revoked. The returned instance is for reading only; it is not
    /// tracked, so a mutation on it is never persisted.
    /// <para>
    /// A <see langword="null"/> answer is read by the caller as "cannot tell" and met with the
    /// conservative BR-206 family revocation, so a store that can re-read answers with the row.
    /// </para>
    /// </summary>
    /// <param name="id">The session identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A fresh, untracked copy of the session, or null when no such row exists.</returns>
    Task<RefreshSession?> FindByIdUntrackedAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Persists staged inserts, revocations and device records.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of rows written.</returns>
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically claims <paramref name="presented"/> for rotation (revoking it as
    /// <paramref name="rotationReason"/> and linking it to
    /// <paramref name="successor"/>), then stages and persists the successor.
    /// <para>
    /// The return value is the whole point: two requests presenting the SAME still-live token both
    /// read an un-revoked row, so a check-then-act rotation mints two successors from one token and
    /// the presented row can never fire reuse detection again (BR-206). Returning
    /// <see langword="false"/> tells the caller it lost that claim; the caller then re-reads the row
    /// (<see cref="FindByIdUntrackedAsync"/>) to tell a sibling rotation inside the reuse grace (a 409
    /// with nothing revoked) or a sign-out, cap eviction or earlier reuse sweep (that request fails
    /// alone) from a replay
    /// (the family is revoked).
    /// </para>
    /// <para>
    /// The claim must be arbitrated where the rows live: the shipped EF store issues a conditional
    /// UPDATE the database decides, and an in-memory store revokes the one instance every reader
    /// shares. A revoke on a tracked copy followed by a save is NOT a claim, since two requests
    /// holding two copies both succeed at it.
    /// </para>
    /// </summary>
    /// <param name="presented">The tracked session behind the presented refresh token.</param>
    /// <param name="successor">The freshly minted session to persist in its place.</param>
    /// <param name="revokedAt">The UTC instant to record on the presented session.</param>
    /// <param name="rotationReason">
    /// <see cref="RefreshSession.ReasonRotated"/> when the client presented this session's own token, or
    /// <see cref="RefreshSession.ReasonRecovered"/> when it is rotated in place of its predecessor.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when this caller claimed the rotation and the successor is persisted;
    /// <see langword="false"/> when the presented session was already revoked, in which case
    /// nothing was written.
    /// </returns>
    Task<bool> TryRotateAsync(
        RefreshSession presented,
        RefreshSession successor,
        DateTime revokedAt,
        string rotationReason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends the sign-in <paramref name="session"/> belongs to: revokes, as
    /// <see cref="RefreshSession.ReasonSignedOut"/>, every un-revoked session of the same user that
    /// carries the same <see cref="RefreshSession.SignInId"/>, and <paramref name="session"/> itself
    /// while it is un-revoked. A device that renewed since the caller read
    /// <paramref name="session"/> lives on in a successor row, so revoking only the row that was read
    /// would leave it signed in. A row with no <see cref="RefreshSession.SignInId"/> names no sign-in
    /// and only ever stands for itself. Rows already revoked keep their first reason and instant.
    /// <para>
    /// As with <see cref="TryRotateAsync"/>, the write must be arbitrated where the rows live, so that
    /// a rotation landing at the same moment leaves no live row behind. A read followed by a save
    /// does not do that, which is why this member has no default implementation. Tracked copies of
    /// the revoked rows may be stale afterwards.
    /// </para>
    /// </summary>
    /// <param name="session">A session of the sign-in to end, revoked or not.</param>
    /// <param name="revokedAt">The UTC instant to record on the sessions this call revokes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when this call revoked a session; <see langword="false"/> when the
    /// sign-in had no un-revoked session left, in which case nothing was written.
    /// </returns>
    Task<bool> RevokeSignInAsync(
        RefreshSession session,
        DateTime revokedAt,
        CancellationToken cancellationToken = default);
}
