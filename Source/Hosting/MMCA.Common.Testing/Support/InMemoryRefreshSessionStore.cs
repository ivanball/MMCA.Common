using MMCA.Common.Application.Auth;
using MMCA.Common.Domain.Auth;

namespace MMCA.Common.Testing.Support;

/// <summary>
/// An in-memory <see cref="IRefreshSessionStore"/> for authentication workflow tests, mirroring the EF
/// implementation's visibility rules.
/// </summary>
/// <remarks>
/// <para>
/// <b>Same instances on every read.</b> The workflow revokes and rotates by mutating what the store
/// returned, so a fake that copied would silently drop every revocation.
/// </para>
/// <para>
/// <b>A staged insert is invisible until it is saved.</b> EF does not read the change tracker from a
/// database query, so <see cref="AddAsync"/> stages and <see cref="SaveChangesAsync"/> publishes; a
/// fake that made an unsaved row visible would let a missing save pass here and fail only against a
/// real database.
/// </para>
/// <para>
/// <b>Ownership is part of the lookup.</b> <see cref="FindByIdAsync"/> matches on the user as well as
/// the id, exactly like the EF store, so another account's session id is indistinguishable from one
/// that never existed.
/// </para>
/// </remarks>
public sealed class InMemoryRefreshSessionStore : IRefreshSessionStore
{
    private readonly List<RefreshSession> _staged = [];
    private readonly List<RefreshSession> _sessions = [];

    /// <summary>Gets every persisted (seeded or saved) session, in insertion order.</summary>
    public IReadOnlyList<RefreshSession> Sessions => _sessions;

    /// <summary>Gets how many times the workflow flushed the store.</summary>
    public int SaveCount { get; private set; }

    /// <summary>
    /// Gets or sets a callback that decides whether <see cref="TryRotateAsync"/> claims the rotation.
    /// A <see langword="false"/> outcome stands in for the database arbitrating a concurrent rotation
    /// of the same token: the loser writes nothing at all. Null (the default) always claims.
    /// </summary>
    public Func<bool>? RotationOutcome { get; set; }

    /// <summary>Places an already-persisted session in the store, bypassing the staged-insert path.</summary>
    /// <param name="session">The session to seed.</param>
    public void Seed(RefreshSession session) => _sessions.Add(session);

    /// <summary>Seeds a live, already-persisted session for the given user.</summary>
    /// <param name="userId">The owning user.</param>
    /// <param name="token">The plaintext refresh token to hash into the seeded row.</param>
    /// <param name="createdAt">The UTC issue instant.</param>
    /// <param name="expiresAt">The UTC expiry instant.</param>
    /// <returns>The seeded session.</returns>
    public RefreshSession SeedLive(UserIdentifierType userId, string token, DateTime createdAt, DateTime expiresAt)
    {
        var session = RefreshSession.Create(userId, token, createdAt, expiresAt).Value!;
        _sessions.Add(session);
        return session;
    }

    /// <inheritdoc />
    public Task AddAsync(RefreshSession session, CancellationToken cancellationToken = default)
    {
        _staged.Add(session);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<RefreshSession?> FindByTokenHashAsync(string tokenHash, CancellationToken cancellationToken = default) =>
        Task.FromResult(_sessions.Find(s => string.Equals(s.TokenHash, tokenHash, StringComparison.Ordinal)));

    /// <inheritdoc />
    public Task<IReadOnlyList<RefreshSession>> GetUnrevokedByUserAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<RefreshSession> live =
        [
            .. _sessions
                .Where(s => EqualityComparer<UserIdentifierType>.Default.Equals(s.UserId, userId) && !s.IsRevoked)
                .OrderBy(s => s.CreatedAt)
                .ThenBy(s => s.Id)
        ];

        return Task.FromResult(live);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RefreshSession>> GetAllByUserAsync(
        UserIdentifierType userId,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<RefreshSession> all =
        [
            .. _sessions
                .Where(s => EqualityComparer<UserIdentifierType>.Default.Equals(s.UserId, userId))
                .OrderBy(s => s.CreatedAt)
                .ThenBy(s => s.Id)
        ];

        return Task.FromResult(all);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The same answer the EF store computes in SQL, folded over the in-memory list: one entry per
    /// <see cref="RefreshSession.SignInId"/> (its earliest issue instant and its newest row), plus each
    /// un-rotated row that has none, newest first and capped.
    /// </remarks>
    public Task<IReadOnlyList<RefreshSessionSignIn>> GetRecentSignInsAsync(
        UserIdentifierType userId,
        int maxSignIns,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSignIns);

        var own = _sessions.Where(s => EqualityComparer<UserIdentifierType>.Default.Equals(s.UserId, userId)).ToList();

        var chains = own
            .Where(s => s.SignInId is not null)
            .GroupBy(s => s.SignInId.GetValueOrDefault())
            .Select(g => new RefreshSessionSignIn(
                g.Key,
                g.Min(s => s.CreatedAt),
                g.MaxBy(s => (s.CreatedAt, s.Id))!));

        var legacy = own
            .Where(s => s.SignInId is null
                && !RefreshSession.IsRotation(s.ReasonRevoked))
            .Select(s => new RefreshSessionSignIn(s.Id, s.CreatedAt, s));

        IReadOnlyList<RefreshSessionSignIn> signIns =
        [
            .. chains.Concat(legacy)
                .OrderByDescending(s => s.StartedAt)
                .ThenByDescending(s => s.SignInId)
                .Take(maxSignIns),
        ];

        return Task.FromResult(signIns);
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<Guid, DateTime>> GetSignInStartsAsync(
        UserIdentifierType userId,
        IReadOnlyCollection<Guid> signInIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signInIds);

        IReadOnlyDictionary<Guid, DateTime> starts = _sessions
            .Where(s => EqualityComparer<UserIdentifierType>.Default.Equals(s.UserId, userId)
                && s.SignInId is { } signIn
                && signInIds.Contains(signIn))
            .GroupBy(s => s.SignInId.GetValueOrDefault())
            .ToDictionary(g => g.Key, g => g.Min(s => s.CreatedAt));

        return Task.FromResult(starts);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<UserIdentifierType>> GetUserIdsWithLiveSessionsAsync(
        DateTime now,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        IReadOnlyList<UserIdentifierType> ids =
        [
            .. _sessions
                .Where(s => s.IsActiveAt(now))
                .Select(s => s.UserId)
                .Distinct()
                .Order()
                .Take(limit)
        ];

        return Task.FromResult(ids);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Always <see langword="null"/>: the in-memory rows share no context with any user query, so
    /// callers take their bounded id-list fallback, exactly as against a split database.
    /// </remarks>
    public IQueryable<UserIdentifierType>? QueryUserIdsWithLiveSessions(Type userEntityType, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(userEntityType);
        return null;
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<UserIdentifierType, int>> CountLiveSessionsByUserAsync(
        IReadOnlyCollection<UserIdentifierType> userIds,
        DateTime now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userIds);

        var requested = userIds.ToHashSet();
        IReadOnlyDictionary<UserIdentifierType, int> counts = _sessions
            .Where(s => requested.Contains(s.UserId) && s.IsActiveAt(now))
            .GroupBy(s => s.UserId)
            .ToDictionary(g => g.Key, g => g.Count());

        return Task.FromResult(counts);
    }

    /// <inheritdoc />
    public Task<RefreshSession?> FindByIdAsync(
        Guid id,
        UserIdentifierType userId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(_sessions.Find(s =>
            s.Id == id && EqualityComparer<UserIdentifierType>.Default.Equals(s.UserId, userId)));

    /// <inheritdoc />
    /// <remarks>
    /// This store has no tracked copy to see past: every read hands out the one persisted instance,
    /// which already reflects any rotation, so the "fresh" read is the same instance.
    /// </remarks>
    public Task<RefreshSession?> FindByIdUntrackedAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(_sessions.Find(s => s.Id == id));

    /// <inheritdoc />
    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        SaveCount++;
        var written = _staged.Count;
        _sessions.AddRange(_staged);
        _staged.Clear();
        return Task.FromResult(written);
    }

    /// <inheritdoc />
    public async Task<bool> TryRotateAsync(
        RefreshSession presented,
        RefreshSession successor,
        DateTime revokedAt,
        string rotationReason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(presented);
        ArgumentNullException.ThrowIfNull(successor);
        ArgumentException.ThrowIfNullOrWhiteSpace(rotationReason);

        if (RotationOutcome is not null && !RotationOutcome())
        {
            return false;
        }

        if (presented.Revoke(revokedAt, rotationReason, successor.TokenHash).IsFailure)
        {
            return false;
        }

        await AddAsync(successor, cancellationToken).ConfigureAwait(false);
        await SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <inheritdoc />
    /// <remarks>Every reader shares one instance per row here, so there is no race to arbitrate.</remarks>
    public async Task<bool> RevokeSignInAsync(
        RefreshSession session,
        DateTime revokedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        var live = _sessions.FindAll(s =>
            !s.IsRevoked
            && s.UserId == session.UserId
            && (s.Id == session.Id || s.SignInId is not null && s.SignInId == session.SignInId));
        if (live.Count == 0)
        {
            return false;
        }

        foreach (var row in live)
        {
            row.Revoke(revokedAt, RefreshSession.ReasonSignedOut);
        }

        await SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}
