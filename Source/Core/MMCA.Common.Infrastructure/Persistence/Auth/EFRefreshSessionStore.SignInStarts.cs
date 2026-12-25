using Microsoft.EntityFrameworkCore;

namespace MMCA.Common.Infrastructure.Persistence.Auth;

/// <content>When each of a user's sign-ins started.</content>
internal sealed partial class EFRefreshSessionStore
{
    /// <inheritdoc />
    /// <remarks>
    /// One grouped query on the <c>(UserId, SignInId, CreatedAt)</c> index that returns one scalar row
    /// per sign-in, so nothing is tracked; an empty request answers empty without touching the database.
    /// </remarks>
    public async Task<IReadOnlyDictionary<Guid, DateTime>> GetSignInStartsAsync(
        UserIdentifierType userId,
        IReadOnlyCollection<Guid> signInIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signInIds);

        Guid?[] ids = [.. signInIds.Distinct()];
        if (ids.Length == 0)
        {
            return new Dictionary<Guid, DateTime>();
        }

        return await Sessions
            .Where(s => s.UserId == userId && ids.Contains(s.SignInId))
            .GroupBy(s => s.SignInId)
            .Select(g => new { SignInId = g.Key, StartedAt = g.Min(s => s.CreatedAt) })
            .ToDictionaryAsync(x => x.SignInId.GetValueOrDefault(), x => x.StartedAt, cancellationToken)
            .ConfigureAwait(false);
    }
}
