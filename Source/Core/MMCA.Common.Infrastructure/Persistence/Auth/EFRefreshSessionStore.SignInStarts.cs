namespace MMCA.Common.Infrastructure.Persistence.Auth;

/// <content>When each of a user's sign-ins started.</content>
internal sealed partial class EFRefreshSessionStore
{
    /// <inheritdoc />
    public Task<IReadOnlyDictionary<Guid, DateTime>> GetSignInStartsAsync(
        UserIdentifierType userId,
        IReadOnlyCollection<Guid> signInIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signInIds);
        return Task.FromResult<IReadOnlyDictionary<Guid, DateTime>>(new Dictionary<Guid, DateTime>());
    }
}
